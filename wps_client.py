"""WPS 365 云盘（business 模式）Cookie 认证客户端。

接口逻辑参考开源项目 WPS-DAV（Go 实现）的 client.go / fs.go / upload.go：
    https://github.com/Micraow/WPS-DAV

⚠️ 本模块依赖 WPS 网页端使用的**非官方逆向接口**，仅适合个人自用；
   WPS 一旦改版可能失效。请遵守学校与金山办公的使用条款。
"""

from __future__ import annotations

import hashlib
import json
import os
import random
import threading
import time
from dataclasses import dataclass, field
from typing import Any, Dict, List, Optional, Tuple

import requests

DRIVE_HOST_PERSONAL = "https://drive.kdocs.cn"
DRIVE_HOST_BUSINESS = "https://365.kdocs.cn"
PREFIX_BUSINESS = "/3rd/drive"
LOGIN_CHECK_URL = "https://account.kdocs.cn/api/v3/islogin"

DEFAULT_UA = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
    "(KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36"
)

PAGE_SIZE = 200


class WpsError(RuntimeError):
    """WPS 接口调用失败。"""

    def __init__(self, message: str, status: Optional[int] = None, result: Optional[str] = None):
        super().__init__(message)
        self.status = status
        self.result = result


@dataclass
class Group:
    group_id: int
    name: str
    raw: Dict[str, Any] = field(default_factory=dict)


@dataclass
class FileInfo:
    group_id: int
    parent_id: int
    id: int
    name: str
    size: int
    ftype: str
    ctime: int = 0
    mtime: int = 0
    raw: Dict[str, Any] = field(default_factory=dict)

    @property
    def is_dir(self) -> bool:
        return self.ftype == "folder"


@dataclass
class Hashes:
    sha1: str
    sha256: str
    md5: str
    size: int


class _StreamReader:
    """把流式 HTTP 响应包装成 wsgidav 需要的 file-like 对象。"""

    def __init__(self, resp: requests.Response):
        self._resp = resp
        self._raw = resp.raw

    def read(self, n: int = -1) -> bytes:
        return self._raw.read(n)

    def close(self) -> None:
        try:
            self._resp.close()
        except Exception:
            pass

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()
        return False


def _redact(url: str) -> str:
    """隐藏预签名 URL 的查询串，避免日志泄露。"""
    try:
        from urllib.parse import urlsplit, urlunsplit

        p = urlsplit(url)
        if p.query:
            return urlunsplit((p.scheme, p.netloc, p.path, "…", ""))
    except Exception:
        pass
    return url


def _to_int(v: Any, default: int = 0) -> int:
    try:
        if isinstance(v, str):
            v = v.strip()
            if not v:
                return default
        return int(v)
    except (TypeError, ValueError):
        return default


def _backoff(attempt: int) -> float:
    d = min(0.5 * (2 ** attempt), 8.0)
    return d + random.uniform(0, 0.25)


class WpsClient:
    def __init__(
        self,
        cookie: str = "",
        user_agent: str = "",
        mode: str = "business",
        company_id: int = 0,
        timeout: int = 60,
    ):
        self.cookie = (cookie or "").strip()
        self.user_agent = user_agent or DEFAULT_UA
        self.mode = mode if mode in ("business", "personal") else "business"
        self.company_id = _to_int(company_id, 0)
        self.timeout = timeout

        self._session = requests.Session()
        self._download_session = requests.Session()
        self._http_lock = threading.RLock()

    # ------------------------------------------------------------------ #
    # host / header helpers
    # ------------------------------------------------------------------ #
    def _drive_host(self) -> str:
        return DRIVE_HOST_PERSONAL if self.mode == "personal" else DRIVE_HOST_BUSINESS

    def _drive_prefix(self) -> str:
        return "" if self.mode == "personal" else PREFIX_BUSINESS

    def _drive_url(self, path: str) -> str:
        return self._drive_host() + self._drive_prefix() + path

    def _api_headers(self) -> Dict[str, str]:
        return {
            "Cookie": self.cookie,
            "User-Agent": self.user_agent,
            "Referer": self._drive_host() + "/",
            "Origin": self._drive_host(),
            "Accept": "application/json, text/plain, */*",
        }

    def _json_headers(self) -> Dict[str, str]:
        h = self._api_headers()
        h["Content-Type"] = "application/json"
        h["X-Requested-With"] = "XMLHttpRequest"
        return h

    # ------------------------------------------------------------------ #
    # low level request helpers
    # ------------------------------------------------------------------ #
    def _get_json(self, url: str, params: Optional[dict] = None) -> dict:
        last: Optional[Exception] = None
        for attempt in range(3):
            try:
                with self._http_lock:
                    resp = self._session.get(
                        url, params=params, headers=self._api_headers(), timeout=self.timeout
                    )
            except requests.RequestException as exc:
                last = exc
                time.sleep(_backoff(attempt))
                continue
            if resp.status_code != 200:
                if resp.status_code >= 500 or resp.status_code == 429:
                    last = WpsError(
                        f"GET {_redact(url)} -> {resp.status_code}: {resp.text[:200]}",
                        resp.status_code,
                    )
                    time.sleep(_backoff(attempt))
                    continue
                raise WpsError(
                    f"GET {_redact(url)} -> {resp.status_code}: {resp.text[:200]}",
                    resp.status_code,
                )
            try:
                return resp.json()
            except ValueError:
                raise WpsError(f"GET {_redact(url)}: 响应不是合法 JSON: {resp.text[:200]}")
        raise last if last else WpsError("请求失败")

    def _request_json(
        self, method: str, url: str, body: Optional[dict], retry_duplicate: bool = False
    ) -> Tuple[dict, int]:
        data = json.dumps(body).encode("utf-8") if body is not None else None
        last: Optional[Exception] = None
        attempts = 4 if retry_duplicate else 3
        for attempt in range(attempts):
            try:
                with self._http_lock:
                    resp = self._session.request(
                        method,
                        url,
                        data=data,
                        headers=self._json_headers(),
                        timeout=self.timeout,
                    )
            except requests.RequestException as exc:
                last = exc
                time.sleep(_backoff(attempt))
                continue
            try:
                parsed = resp.json()
            except ValueError:
                parsed = {}
            result = parsed.get("result")
            ok = resp.status_code == 200 and result in (None, "", "ok")
            if ok:
                return parsed, resp.status_code
            # WPS 对文件夹连续操作会返回 fileTaskDuplicated(403)，稍等重试
            if (
                retry_duplicate
                and resp.status_code == 403
                and result == "fileTaskDuplicated"
                and attempt < attempts - 1
            ):
                time.sleep(0.5)
                continue
            err = WpsError(
                f"{method} {_redact(url)} -> {resp.status_code}: "
                f"{result or ''} {parsed.get('msg') or resp.text[:160]}",
                resp.status_code,
                result,
            )
            if resp.status_code >= 500 or resp.status_code == 429:
                last = err
                time.sleep(_backoff(attempt))
                continue
            raise err
        raise last if last else WpsError("请求失败")

    # ------------------------------------------------------------------ #
    # auth / account
    # ------------------------------------------------------------------ #
    def check_login(self) -> dict:
        resp = self._session.get(LOGIN_CHECK_URL, headers=self._api_headers(), timeout=self.timeout)
        if resp.status_code != 200:
            raise WpsError(
                f"islogin -> {resp.status_code}（Cookie 可能已过期）", resp.status_code
            )
        data = resp.json()
        if data.get("result") not in (None, "", "ok"):
            raise WpsError(f"islogin: {data.get('msg') or data.get('result')}")
        cid = _to_int(data.get("current_companyid")) or _to_int(data.get("companyid"))
        if cid and not self.company_id:
            self.company_id = cid
        return data

    def _require_company(self) -> int:
        if not self.company_id:
            self.check_login()
        if not self.company_id:
            raise WpsError("无法确定企业 ID（company_id），请在 config.toml 的 [auth] 里手动填写")
        return self.company_id

    # ------------------------------------------------------------------ #
    # drives / groups
    # ------------------------------------------------------------------ #
    def list_groups(self) -> List[Group]:
        if self.mode == "personal":
            data = self._get_json(self._drive_url("/api/v3/groups"))
            if data.get("result") not in (None, "", "ok"):
                raise WpsError(f"list groups: {data.get('msg')}")
            out: List[Group] = []
            for g in data.get("groups", []):
                gid = _to_int(g.get("id"))
                out.append(Group(gid, g.get("name") or f"group-{gid}", g))
            return out

        company = self._require_company()
        url = (
            f"{DRIVE_HOST_BUSINESS}/3rd/plus/groups/v1/companies/{company}"
            f"/users/self/groups/private"
        )
        data = self._get_json(url)
        out = []
        for g in data.get("groups", []):
            gid = _to_int(g.get("group_id")) or _to_int(g.get("id")) or _to_int(g.get("groupid"))
            if gid == 0:
                continue
            out.append(Group(gid, g.get("name") or f"group-{gid}", g))
        return out

    # ------------------------------------------------------------------ #
    # listing / download
    # ------------------------------------------------------------------ #
    def list_dir(self, group_id: int, parent_id: int) -> List[FileInfo]:
        result: List[FileInfo] = []
        offset = 0
        for _page in range(500):
            url = self._drive_url(f"/api/v5/groups/{group_id}/files")
            data = self._get_json(
                url, params={"parentid": parent_id, "offset": offset, "count": PAGE_SIZE}
            )
            if data.get("result") not in (None, "", "ok"):
                raise WpsError(f"list files: {data.get('msg') or data.get('result')}")
            items = data.get("files") or []
            for f in items:
                result.append(_parse_file(group_id, parent_id, f))
            nxt = data.get("next_offset")
            if nxt is None or _to_int(nxt, -1) < 0 or not items:
                return result
            offset = _to_int(nxt)
        raise WpsError(f"list files: 分页过多（group={group_id} parent={parent_id}）")

    def download_url(self, group_id: int, file_id: int) -> str:
        url = self._drive_url(f"/api/v5/groups/{group_id}/files/{file_id}/download")
        data = self._get_json(url, params={"support_checksums": "sha1"})
        u = data.get("url")
        if not u:
            raise WpsError(f"download: {data.get('msg') or '空 url'}")
        return u

    def open_download(self, group_id: int, file_id: int) -> _StreamReader:
        url = self.download_url(group_id, file_id)
        headers = {
            "User-Agent": self.user_agent,
            "Referer": self._drive_host() + "/",
            "Cookie": self.cookie,
        }
        resp = self._download_session.get(
            url, headers=headers, stream=True, timeout=(self.timeout, None)
        )
        if resp.status_code >= 400:
            body = b""
            try:
                body = resp.raw.read(200)
            except Exception:
                pass
            resp.close()
            raise WpsError(
                f"download body -> {resp.status_code}: {body[:160]!r}", resp.status_code
            )
        return _StreamReader(resp)

    # ------------------------------------------------------------------ #
    # mutations: mkdir / rename / move / copy / delete
    # ------------------------------------------------------------------ #
    def mkdir(self, group_id: int, parent_id: int, name: str) -> int:
        url = self._drive_url("/api/v5/files/folder")
        body = {"groupid": group_id, "parentid": parent_id, "name": name}
        parsed, _ = self._request_json("POST", url, body, retry_duplicate=True)
        new_id = _to_int(parsed.get("id"))
        if new_id == 0:
            raise WpsError("mkdir: 响应缺少 id")
        return new_id

    def rename(self, group_id: int, file_id: int, new_name: str) -> None:
        url = self._drive_url(f"/api/v3/groups/{group_id}/files/{file_id}")
        self._request_json("PUT", url, {"fname": new_name}, retry_duplicate=True)

    def move(self, src_group_id: int, file_id: int, target_group_id: int, target_parent_id: int) -> None:
        url = self._drive_url(f"/api/v3/groups/{src_group_id}/files/batch/move")
        body = {
            "fileids": [file_id],
            "target_groupid": target_group_id,
            "target_parentid": target_parent_id,
        }
        self._request_json("POST", url, body, retry_duplicate=True)

    def copy(self, src_group_id: int, file_id: int, target_group_id: int, target_parent_id: int) -> None:
        url = self._drive_url(f"/api/v3/groups/{src_group_id}/files/batch/copy")
        body = {
            "fileids": [file_id],
            "groupid": src_group_id,
            "target_groupid": target_group_id,
            "target_parentid": target_parent_id,
            "duplicated_name_model": 1,
        }
        self._request_json("POST", url, body, retry_duplicate=True)

    def delete(self, group_id: int, file_id: int) -> None:
        url = self._drive_url(f"/api/v3/groups/{group_id}/files/batch/delete")
        self._request_json("POST", url, {"fileids": [file_id]}, retry_duplicate=True)

    # ------------------------------------------------------------------ #
    # upload (three-step)
    # ------------------------------------------------------------------ #
    @staticmethod
    def hash_stream(fileobj) -> Hashes:
        h1 = hashlib.sha1()
        h256 = hashlib.sha256()
        h5 = hashlib.md5()
        n = 0
        while True:
            chunk = fileobj.read(1024 * 1024)
            if not chunk:
                break
            n += len(chunk)
            h1.update(chunk)
            h256.update(chunk)
            h5.update(chunk)
        return Hashes(h1.hexdigest(), h256.hexdigest(), h5.hexdigest(), n)

    def upload_fileobj(
        self,
        group_id: int,
        parent_id: int,
        name: str,
        fileobj,
        hashes: Hashes,
        overwrite_file_id: Optional[int] = None,
    ) -> dict:
        plan = self._create_update(group_id, parent_id, name, hashes, overwrite_file_id)
        stored = self._put_store(plan, fileobj, hashes)
        return self._commit(group_id, parent_id, name, plan, stored, hashes, overwrite_file_id)

    def _create_update(
        self,
        group_id: int,
        parent_id: int,
        name: str,
        hashes: Hashes,
        overwrite_file_id: Optional[int],
    ) -> dict:
        body = {
            "group_id": str(group_id),
            "name": name,
            "parent_id": str(parent_id),
            "sha1": hashes.sha1,
            "sha256": hashes.sha256,
            "md5": hashes.md5,
            "size": str(hashes.size),
            "client_stores": "ks3",
            "with_rapid": True,
        }
        if overwrite_file_id:
            body["file_id"] = str(overwrite_file_id)
        url = self._drive_url("/api/v5/files/upload/create_update")
        parsed, _ = self._request_json("PUT", url, body)
        if not parsed.get("url"):
            raise WpsError("create_update: 响应没有上传地址")
        return parsed

    def _put_store(self, plan: dict, fileobj, hashes: Hashes) -> dict:
        method = (plan.get("method") or "PUT").upper()
        url = plan["url"]
        req = plan.get("request") or {}
        plan_headers = {str(k): str(v) for k, v in (req.get("headers") or {}).items()}
        form_data = req.get("formData") or {}

        fileobj.seek(0)
        try:
            if form_data:
                files = {"file": ("blob", fileobj)}
                resp = requests.request(
                    method,
                    url,
                    data={str(k): str(v) for k, v in form_data.items()},
                    files=files,
                    headers={k: v for k, v in plan_headers.items() if k.lower() != "content-type"},
                    timeout=self.timeout,
                )
            else:
                headers = dict(plan_headers)
                headers["User-Agent"] = self.user_agent
                headers["Content-Length"] = str(hashes.size)
                resp = requests.request(method, url, data=fileobj, headers=headers, timeout=self.timeout)
        except requests.RequestException as exc:
            raise WpsError(f"store put: {exc}")

        body = resp.content[:1024]
        expect = (plan.get("response") or {}).get("expect_code") or []
        ok = 200 <= resp.status_code < 300 or resp.status_code in expect
        if not ok:
            resp.close()
            raise WpsError(f"store put -> {resp.status_code}: {body[:160]!r}", resp.status_code)

        parsed = {}
        try:
            parsed = resp.json()
        except ValueError:
            pass

        response_cfg = plan.get("response") or {}
        etag = _resp_arg(response_cfg.get("args_etag"), resp.headers, parsed)
        if not etag:
            etag = _normalize_etag(resp.headers.get("ETag", "")) or _normalize_etag(parsed.get("md5", ""))
        key = _resp_arg(response_cfg.get("args_key"), resp.headers, parsed)
        if not key:
            key = parsed.get("newfilename") or ""
        if not key and len(parsed.get("sha1", "")) == 40:
            key = parsed["sha1"]
        if not key:
            key = resp.headers.get("x-obs-save-key", "")
        sha1 = parsed.get("sha1") or (key if len(key) == 40 else hashes.sha1)
        resp.close()
        if not key:
            raise WpsError(f"store put: 无法确定对象 key: {body[:160]!r}")
        return {"key": key, "etag": etag, "sha1": sha1}

    def _commit(
        self,
        group_id: int,
        parent_id: int,
        name: str,
        plan: dict,
        stored: dict,
        hashes: Hashes,
        overwrite_file_id: Optional[int],
    ) -> dict:
        body = {
            "etag": stored.get("etag", ""),
            "groupid": group_id,
            "key": stored["key"],
            "name": name,
            "parentid": parent_id,
            "sha1": stored.get("sha1", hashes.sha1),
            "size": hashes.size,
            "store": plan.get("store", ""),
            "storekey": stored["key"],
        }
        if overwrite_file_id:
            body["file_id"] = overwrite_file_id
            body["isUpNewVer"] = True
        url = self._drive_url("/api/v5/files/file")
        parsed, _ = self._request_json("POST", url, body)
        return parsed

    # ------------------------------------------------------------------ #
    # quota (optional)
    # ------------------------------------------------------------------ #
    def quota(self) -> Tuple[int, int]:
        if self.mode == "personal":
            data = self._get_json(self._drive_url("/api/v3/spaces"))
            return _to_int(data.get("total")), _to_int(data.get("used"))
        company = self._require_company()
        url = (
            f"{DRIVE_HOST_BUSINESS}/3rd/plussvr/compose/v1/u/companies/"
            f"batch/service-space?comp_ids={company}"
        )
        data = self._get_json(url)
        infos = data.get("info") or []
        for it in infos:
            if _to_int(it.get("id")) == company or len(infos) == 1:
                return _to_int(it.get("space_total")), _to_int(it.get("space_used"))
        return 0, 0


def _parse_file(group_id: int, parent_id: int, raw: dict) -> FileInfo:
    return FileInfo(
        group_id=_to_int(raw.get("groupid"), group_id),
        parent_id=_to_int(raw.get("parentid"), parent_id),
        id=_to_int(raw.get("id")),
        name=raw.get("fname") or "",
        size=_to_int(raw.get("fsize")),
        ftype=raw.get("ftype") or ("folder" if raw.get("ftype") == "folder" else "file"),
        ctime=_to_int(raw.get("ctime")),
        mtime=_to_int(raw.get("mtime")),
        raw=raw,
    )


def _resp_arg(spec: Optional[str], headers, body: dict) -> str:
    if not spec:
        return ""
    if spec.startswith("header."):
        return headers.get(spec[len("header."):], "") or ""
    if spec.startswith("body."):
        key = spec[len("body."):]
        val = body.get(key)
        return val if isinstance(val, str) else ""
    return ""


def _normalize_etag(value: str) -> str:
    value = (value or "").strip()
    if value.startswith("W/"):
        value = value[2:]
    return value.strip('"')
