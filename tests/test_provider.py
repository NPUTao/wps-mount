import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

from wps_client import FileInfo, Group
from wps_provider import WpsProvider


class FakeClient:
    def __init__(self):
        self.made = []
        self.deleted = []
        self.renamed = []
        self.moved = []
        self.copied = []
        self._data = {
            (1, 0): [
                FileInfo(1, 0, 10, "sub", 0, "folder"),
                FileInfo(1, 0, 11, "a.txt", 5, "file"),
            ],
            (1, 10): [FileInfo(1, 10, 20, "b.doc", 9, "file")],
            (2, 0): [],
        }

    def list_groups(self):
        return [Group(1, "我的云文档"), Group(2, "团队/A")]

    def list_dir(self, g, p):
        return list(self._data.get((g, p), []))

    def mkdir(self, g, p, n):
        self.made.append((g, p, n))
        return 99

    def delete(self, g, f):
        self.deleted.append((g, f))

    def rename(self, g, f, n):
        self.renamed.append((g, f, n))

    def move(self, sg, f, tg, tp):
        self.moved.append((sg, f, tg, tp))

    def copy(self, sg, f, tg, tp):
        self.copied.append((sg, f, tg, tp))


class TestProvider(unittest.TestCase):
    def setUp(self):
        self.client = FakeClient()
        self.provider = WpsProvider(self.client, cache_ttl=0, root_group="*")
        self.environ = {"wsgidav.provider": self.provider, "wsgidav.config": {}}
        self.provider.ensure_groups()

    def test_group_dirname_sanitized(self):
        self.assertIn("我的云文档", self.provider._group_dirnames)
        self.assertIn("团队_A", self.provider._group_dirnames)

    def test_root(self):
        root = self.provider.get_resource_inst("/", self.environ)
        self.assertTrue(root.is_collection)
        names = root.get_member_names()
        self.assertIn("我的云文档", names)
        self.assertIn("团队_A", names)

    def test_dir_listing(self):
        res = self.provider.get_resource_inst("/我的云文档", self.environ)
        self.assertTrue(res.is_collection)
        self.assertEqual(set(res.get_member_names()), {"sub", "a.txt"})

    def test_file(self):
        res = self.provider.get_resource_inst("/我的云文档/a.txt", self.environ)
        self.assertFalse(res.is_collection)
        self.assertEqual(res.get_content_length(), 5)
        self.assertEqual(res.get_content_type(), "text/plain")
        self.assertFalse(res.support_etag())
        self.assertFalse(res.support_ranges())

    def test_nested_file(self):
        res = self.provider.get_resource_inst("/我的云文档/sub/b.doc", self.environ)
        self.assertFalse(res.is_collection)
        self.assertEqual(res.get_display_name(), "b.doc")
        self.assertEqual(res.get_content_length(), 9)

    def test_missing(self):
        self.assertIsNone(self.provider.get_resource_inst("/不存在/x", self.environ))
        self.assertIsNone(self.provider.get_resource_inst("/我的云文档/没有.txt", self.environ))

    def test_resolve_dest(self):
        gid, parent, name = self.provider.resolve_dest("/我的云文档/sub/x.txt")
        self.assertEqual((gid, parent, name), (1, 10, "x.txt"))

    def test_mkdir(self):
        res = self.provider.get_resource_inst("/我的云文档", self.environ)
        res.create_collection("newdir")
        self.assertIn((1, 0, "newdir"), self.client.made)

    def test_delete(self):
        res = self.provider.get_resource_inst("/我的云文档/a.txt", self.environ)
        res.delete()
        self.assertIn((1, 11), self.client.deleted)


class TestFlattenDefault(unittest.TestCase):
    """默认单一网盘模式：根目录直接是「我的云文档」，且可写。"""

    def setUp(self):
        self.client = FakeClient()
        self.provider = WpsProvider(self.client, cache_ttl=0)  # 默认自动平铺
        self.environ = {"wsgidav.provider": self.provider, "wsgidav.config": {}}
        self.provider.ensure_groups()

    def test_root_is_default_group(self):
        root = self.provider.get_resource_inst("/", self.environ)
        self.assertTrue(root.is_collection)
        self.assertEqual(set(root.get_member_names()), {"sub", "a.txt"})

    def test_file_at_root(self):
        res = self.provider.get_resource_inst("/a.txt", self.environ)
        self.assertFalse(res.is_collection)
        self.assertEqual(res.get_content_length(), 5)

    def test_nested(self):
        res = self.provider.get_resource_inst("/sub/b.doc", self.environ)
        self.assertFalse(res.is_collection)
        self.assertEqual(res.get_content_length(), 9)

    def test_resolve_dest_root(self):
        self.assertEqual(self.provider.resolve_dest("/x.txt"), (1, 0, "x.txt"))

    def test_mkdir_at_root(self):
        root = self.provider.get_resource_inst("/", self.environ)
        root.create_collection("newdir")
        self.assertIn((1, 0, "newdir"), self.client.made)


if __name__ == "__main__":
    unittest.main()