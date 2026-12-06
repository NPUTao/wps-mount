"""把 WPS 云盘映射为 WebDAV 资源（wsgidav 自定义 Provider）。

路径模型（默认 = 单一网盘模式，像 OneDrive 一样根目录可写）：
    /                         -> 选定的网盘（默认「我的云文档」）根目录
    /<子目录>/<文件>           -> 逐级映射到 WPS 的 file id

当 root_group == "*" 时切换为多网盘汇总模式：
    /                         -> 汇总（列出所有文档库）
    /<文档库名>/<子目录>/<文件>

写操作后会主动失效对应目录缓存。
"""

from __future__ import annotations

import mimetypes
import tempfile
import threading
import time
from typing import Dict, List, Optional, Tuple

from wsgidav import util
from wsgidav.dav_error import HTTP_CONFLICT, HTTP_FORBIDDEN, HTTP_NOT_FOUND, DAVError
from wsgidav.dav_provider import DAVCollection, DAVNonCollection, DAVProvider

from wps_client import FileInfo, WpsClient

_MS_THRESHOLD = 10_000_000_000

# 自动挑默认网盘时优先匹配的名字关键字
_DEFAULT_GROUP_HINTS = ("我的云文档", "个人空间", "我的文档", "个人盘")


def _to_epoch(value: int) -> Optional[float]:
    if not value:
        return None
    v = float(value)
    if v > _MS_THRESHOLD:
        v = v / 1000.0
    return v


def _find_entry(entries: List[FileInfo], name: str) -> Optional[FileInfo]:
    for e in entries:
        if e.name == name:
            return e
    return None


def _sanitize_dirname(name: str) -> str:
    if not name:
        return ""
    out = []
    for ch in name:
        if ch in '\\/:*?"<>|':
            out.append("_")
        else:
            out.append(ch)
    return "".join(out).strip().rstrip(".")


class WpsProvider(DAVProvider):
    def __init__(self, client: WpsClient, cache_ttl: int = 20, root_group: str = ""):
        super().__init__()
        self.client = client
        self.cache_ttl = max(0, int(cache_ttl))
        # root_group: "" = 自动选默认网盘并平铺到根；"*" = 多网盘汇总；其它 = 名字/ID/关键字
        self.requested_root = (root_group or "").strip()
        self._lock = threading.RLock()
        self._groups: List = []
        self._groups_ts = 0.0
        self._group_dirnames: Dict[str, object] = {}
        self._dir_cache: Dict[Tuple[int, int], Tuple[float, List[FileInfo]]] = {}
        self._single = False
        self._root_gid: Optional[int] = None
        self._root_name: Optional[str] = None

    # ------------------------------------------------------------------ #
    # groups / 选择根网盘 / 目录缓存
    # ------------------------------------------------------------------ #
    def ensure_groups(self, force: bool = False) -> List:
        with self._lock:
            now = time.time()
            if force or not self._groups or (now - self._groups_ts) > max(self.cache_ttl * 10, 60):
                groups = self.client.list_groups()
                mapping: Dict[str, object] = {}
                for g in groups:
                    base = _sanitize_dirname(g.name) or f"group-{g.group_id}"
                    name = base
                    if name in mapping:
                        name = f"{base} ({g.group_id})"
                    i = 2
                    while name in mapping:
                        name = f"{base} ({g.group_id})-{i}"
                        i += 1
                    mapping[name] = g
                self._groups = groups
                self._group_dirnames = mapping
                self._groups_ts = now
                self._select_root_locked()
            return self._groups

    def _select_root_locked(self) -> None:
        groups = self._groups
        if not groups:
            self._single = False
            self._root_gid = None
            self._root_name = None
            return
        if self.requested_root == "*":
            self._single = False
            return
        chosen = None
        req = self.requested_root
        if req:
            if req.isdigit():
                for g in groups:
                    if int(g.group_id) == int(req):
                        chosen = g
                        break
            if chosen is None:
                for g in groups:
                    if g.name == req:
                        chosen = g
                        break
            if chosen is None:
                for g in groups:
                    if req in g.name:
                        chosen = g
                        break
        if chosen is None:
            for g in groups:
                if any(h in g.name for h in _DEFAULT_GROUP_HINTS):
                    chosen = g
                    break
        if chosen is None:
            chosen = groups[0]
        self._single = True
        self._root_gid = chosen.group_id
        self._root_name = chosen.name

    def list_dir(self, group_id: int, parent_id: int, force: bool = False) -> List[FileInfo]:
        with self._lock:
            key = (group_id, parent_id)
            now = time.time()
            if not force and key in self._dir_cache:
                ts, entries = self._dir_cache[key]
                if now - ts <= self.cache_ttl:
                    return entries
        entries = self.client.list_dir(group_id, parent_id)
        with self._lock:
            self._dir_cache[(group_id, parent_id)] = (time.time(), entries)
        return entries

    def invalidate(self, group_id: int, parent_id: int) -> None:
        with self._lock:
            self._dir_cache.pop((group_id, parent_id), None)

    # ------------------------------------------------------------------ #
    # 目标路径解析（供 copy/move/mkdir）
    # ------------------------------------------------------------------ #
    def resolve_dest(self, dest_path: str) -> Tuple[int, int, str]:
        self.ensure_groups()
        parts = [p for p in dest_path.split("/") if p]
        if not parts:
            raise DAVError(HTTP_CONFLICT, "非法的目标路径")

        if self._single:
            gid = self._root_gid
            parent = 0
            for seg in parts[:-1]:
                entry = _find_entry(self.list_dir(gid, parent), seg)
                if entry is None or not entry.is_dir:
                    raise DAVError(HTTP_CONFLICT, f"目标父目录不存在: {seg}")
                parent = entry.id
            return gid, parent, parts[-1]

        group = self._group_dirnames.get(parts[0])
        if group is None:
            raise DAVError(HTTP_CONFLICT, f"目标文档库不存在: {parts[0]}")
        gid = group.group_id
        parent = 0
        for seg in parts[1:-1]:
            entry = _find_entry(self.list_dir(gid, parent), seg)
            if entry is None or not entry.is_dir:
                raise DAVError(HTTP_CONFLICT, f"目标父目录不存在: {seg}")
            parent = entry.id
        return gid, parent, parts[-1]

    # ------------------------------------------------------------------ #
    # DAVProvider
    # ------------------------------------------------------------------ #
    def get_resource_inst(self, path: str, environ: dict):
        self.ensure_groups()

        if self._single:
            return self._resolve_in_group(self._root_gid, self._root_name, path, environ)

        # 多网盘汇总模式
        if path in ("", "/"):
            return _WpsRoot("/", environ)
        parts = [p for p in path.split("/") if p]
        group = self._group_dirnames.get(parts[0])
        if group is None:
            return None
        if len(parts) == 1:
            return _WpsDir("/" + parts[0], environ, group.group_id, 0, group.name)

        gid = group.group_id
        parent_id = 0
        cur = "/" + parts[0]
        for idx in range(1, len(parts)):
            seg = parts[idx]
            entry = _find_entry(self.list_dir(gid, parent_id), seg)
            if entry is None:
                return None
            cur += "/" + seg
            is_last = idx == len(parts) - 1
            if entry.is_dir:
                if is_last:
                    return _WpsDir(cur, environ, gid, entry.id, entry.name, entry)
                parent_id = entry.id
            else:
                if not is_last:
                    return None
                return _WpsFile(cur, environ, gid, entry.id, parent_id, entry.name, entry)
        return None

    def _resolve_in_group(self, gid: int, group_name: str, path: str, environ: dict):
        parts = [p for p in path.split("/") if p]
        if not parts:
            return _WpsDir("/", environ, gid, 0, group_name)
        parent = 0
        cur = ""
        for idx, seg in enumerate(parts):
            entry = _find_entry(self.list_dir(gid, parent), seg)
            if entry is None:
                return None
            cur += "/" + seg
            is_last = idx == len(parts) - 1
            if entry.is_dir:
                if is_last:
                    return _WpsDir(cur, environ, gid, entry.id, entry.name, entry)
                parent = entry.id
            else:
                if not is_last:
                    return None
                return _WpsFile(cur, environ, gid, entry.id, parent, entry.name, entry)
        return None


class _WpsRoot(DAVCollection):
    """多网盘汇总模式的根（只读容器，列出各文档库）。"""

    def __init__(self, path: str, environ: dict):
        super().__init__(path, environ)

    def get_display_name(self) -> str:
        return "WPS 云盘"

    def get_member_names(self) -> List[str]:
        self.provider.ensure_groups()
        return list(self.provider._group_dirnames.keys())

    def get_member(self, name: str):
        group = self.provider._group_dirnames.get(name)
        if group is None:
            return None
        return _WpsDir(util.join_uri(self.path, name), self.environ, group.group_id, 0, group.name)

    def create_collection(self, name: str):
        raise DAVError(HTTP_FORBIDDEN, "最外层是网盘汇总目录，请进入具体网盘后再操作")

    def create_empty_resource(self, name: str):
        raise DAVError(HTTP_FORBIDDEN, "最外层是网盘汇总目录，请进入具体网盘后再操作")

    def support_recursive_delete(self) -> bool:
        return False


class _WpsDir(DAVCollection):
    def __init__(
        self,
        path: str,
        environ: dict,
        group_id: int,
        folder_id: int,
        display_name: Optional[str] = None,
        entry: Optional[FileInfo] = None,
    ):
        super().__init__(path, environ)
        self.group_id = group_id
        self.folder_id = folder_id
        self._display_name = display_name
        self._entry = entry

    def get_display_name(self) -> str:
        return self._display_name or self.name

    def get_last_modified(self) -> Optional[float]:
        if self._entry is not None:
            return _to_epoch(self._entry.mtime)
        return None

    def get_creation_date(self) -> Optional[float]:
        if self._entry is not None:
            return _to_epoch(self._entry.ctime)
        return None

    def get_etag(self):
        return None

    def support_etag(self) -> bool:
        return False

    def get_member_names(self) -> List[str]:
        return [e.name for e in self.provider.list_dir(self.group_id, self.folder_id)]

    def get_member(self, name: str):
        entry = _find_entry(self.provider.list_dir(self.group_id, self.folder_id), name)
        if entry is None:
            return None
        child_path = util.join_uri(self.path, name)
        if entry.is_dir:
            return _WpsDir(child_path, self.environ, self.group_id, entry.id, entry.name, entry)
        return _WpsFile(child_path, self.environ, self.group_id, entry.id, self.folder_id, entry.name, entry)

    def create_collection(self, name: str):
        new_id = self.provider.client.mkdir(self.group_id, self.folder_id, name)
        self.provider.invalidate(self.group_id, self.folder_id)
        return _WpsDir(util.join_uri(self.path, name), self.environ, self.group_id, new_id, name)

    def create_empty_resource(self, name: str):
        return _WpsFile(util.join_uri(self.path, name), self.environ, self.group_id, None, self.folder_id, name, None)

    def delete(self):
        if self.folder_id == 0:
            raise DAVError(HTTP_FORBIDDEN, "不能删除网盘根目录")
        self.provider.client.delete(self.group_id, self.folder_id)
        self.provider.invalidate(self.group_id, self.folder_id)

    def support_recursive_delete(self) -> bool:
        return True

    def copy_move_single(self, dest_path, *, is_move):
        gid, parent_id, dest_name = self.provider.resolve_dest(dest_path)
        if is_move:
            if gid == self.group_id and parent_id == self.folder_id:
                if dest_name != self._display_name:
                    self.provider.client.rename(self.group_id, self.folder_id, dest_name)
            else:
                self.provider.client.move(self.group_id, self.folder_id, gid, parent_id)
                if dest_name != self._display_name:
                    self.provider.client.rename(gid, self.folder_id, dest_name)
        else:
            self.provider.client.copy(self.group_id, self.folder_id, gid, parent_id)
            _maybe_rename_copy(self.provider, gid, parent_id, self._display_name, dest_name)
        self.provider.invalidate(self.group_id, self.folder_id)
        self.provider.invalidate(gid, parent_id)

    # 原生处理 MOVE/COPY，避免 wsgidav 的「复制后再删除源」把刚改名的同一对象删掉
    def handle_move(self, dest_path):
        self.copy_move_single(dest_path, is_move=True)
        return True

    def handle_copy(self, dest_path, *, depth_infinity):
        self.copy_move_single(dest_path, is_move=False)
        return True


class _SpoolWriter:
    """可写临时缓冲；wsgidav 在 end_write 前会 close()，这里做成只刷新不真正关闭。"""

    def __init__(self, max_size: int = 8 * 1024 * 1024):
        self._f = tempfile.SpooledTemporaryFile(max_size=max_size)

    def write(self, data):
        return self._f.write(data)

    def writelines(self, lines):
        return self._f.writelines(lines)

    def close(self):
        try:
            self._f.flush()
        except Exception:
            pass

    def real_close(self):
        try:
            self._f.close()
        except Exception:
            pass

    def seek(self, *args):
        return self._f.seek(*args)

    def tell(self):
        return self._f.tell()

    def read(self, *args):
        return self._f.read(*args)


class _WpsFile(DAVNonCollection):
    def __init__(
        self,
        path: str,
        environ: dict,
        group_id: int,
        file_id: Optional[int],
        parent_id: int,
        name: Optional[str] = None,
        entry: Optional[FileInfo] = None,
    ):
        super().__init__(path, environ)
        self.group_id = group_id
        self.file_id = file_id
        self.parent_id = parent_id
        self._name = name or util.get_uri_name(path)
        self._entry = entry
        self._spool = None

    def get_display_name(self) -> str:
        return self._name

    def get_content_length(self):
        if self._entry is not None:
            return self._entry.size
        return 0

    def get_content_type(self):
        guess = mimetypes.guess_type(self._name)[0]
        return guess or "application/octet-stream"

    def get_last_modified(self):
        if self._entry is not None:
            return _to_epoch(self._entry.mtime)
        return None

    def get_creation_date(self):
        if self._entry is not None:
            return _to_epoch(self._entry.ctime)
        return None

    def get_etag(self):
        return None

    def support_etag(self) -> bool:
        return False

    def support_ranges(self) -> bool:
        return False

    def get_content(self):
        if self.file_id is None:
            raise DAVError(HTTP_NOT_FOUND, "文件不存在")
        return self.provider.client.open_download(self.group_id, self.file_id)

    def begin_write(self, *, content_type=None):
        self._spool = _SpoolWriter()
        return self._spool

    def end_write(self, *, with_errors):
        if with_errors or self._spool is None:
            return
        spool = self._spool
        try:
            spool.seek(0)
            hashes = self.provider.client.hash_stream(spool)
            spool.seek(0)
            result = self.provider.client.upload_fileobj(
                self.group_id,
                self.parent_id,
                self._name,
                spool,
                hashes,
                overwrite_file_id=self.file_id,
            )
            new_id = _safe_int(result.get("id"))
            if new_id:
                self.file_id = new_id
            self.provider.invalidate(self.group_id, self.parent_id)
        finally:
            spool.real_close()
            self._spool = None

    def delete(self):
        if self.file_id is None:
            raise DAVError(HTTP_NOT_FOUND, "文件不存在")
        self.provider.client.delete(self.group_id, self.file_id)
        self.provider.invalidate(self.group_id, self.parent_id)

    def copy_move_single(self, dest_path, *, is_move):
        if self.file_id is None:
            raise DAVError(HTTP_NOT_FOUND, "文件不存在")
        gid, parent_id, dest_name = self.provider.resolve_dest(dest_path)
        if is_move:
            if gid == self.group_id and parent_id == self.parent_id:
                if dest_name != self._name:
                    self.provider.client.rename(self.group_id, self.file_id, dest_name)
            else:
                self.provider.client.move(self.group_id, self.file_id, gid, parent_id)
                if dest_name != self._name:
                    self.provider.client.rename(gid, self.file_id, dest_name)
        else:
            self.provider.client.copy(self.group_id, self.file_id, gid, parent_id)
            _maybe_rename_copy(self.provider, gid, parent_id, self._name, dest_name)
        self.provider.invalidate(self.group_id, self.parent_id)
        self.provider.invalidate(gid, parent_id)

    # 原生处理 MOVE/COPY（同上，文件重命名关键修复）
    def handle_move(self, dest_path):
        self.copy_move_single(dest_path, is_move=True)
        return True

    def handle_copy(self, dest_path, *, depth_infinity):
        self.copy_move_single(dest_path, is_move=False)
        return True


def _maybe_rename_copy(provider: WpsProvider, dst_gid: int, dst_parent: int, src_name: str, dest_name: str) -> None:
    if dest_name == src_name:
        return
    try:
        entries = provider.client.list_dir(dst_gid, dst_parent)
    except Exception:
        return
    candidate = None
    for e in entries:
        if e.name == src_name:
            candidate = e
    if candidate is not None:
        try:
            provider.client.rename(dst_gid, candidate.id, dest_name)
        except Exception:
            pass


def _safe_int(value) -> int:
    try:
        return int(value)
    except (TypeError, ValueError):
        return 0
