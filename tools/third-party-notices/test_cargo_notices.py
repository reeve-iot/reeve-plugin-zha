import importlib.util
import pathlib
import tempfile
import unittest

SCRIPT = pathlib.Path(__file__).with_name("cargo-notices.py")
SPEC = importlib.util.spec_from_file_location("cargo_notices", SCRIPT)
notices = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(notices)


class CargoNotices(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)

    def metadata(self, licence, text="Copyright someone", kind=None):
        folder = pathlib.Path(self.folder.name, "package")
        folder.mkdir(exist_ok=True)
        if text:
            folder.joinpath("LICENSE").write_text(text)
        return {
            "packages": [
                {"id": "root", "name": "root", "version": "1", "license": "MIT", "manifest_path": "root/Cargo.toml"},
                {"id": "used", "name": "used", "version": "2", "license": licence, "manifest_path": str(folder / "Cargo.toml")},
            ],
            "resolve": {"root": "root", "nodes": [
                {"id": "root", "deps": [{"pkg": "used", "dep_kinds": [{"kind": kind}]}]},
                {"id": "used", "deps": []},
            ]},
        }

    def test_a_shipped_package_is_listed_with_its_text(self):
        written = notices.notices(self.metadata("MIT OR GPL-3.0-only"))
        self.assertIn("## used 2", written)
        self.assertIn("Copyright someone", written)

    def test_a_package_that_only_builds_is_left_out(self):
        self.assertNotIn("used", notices.notices(self.metadata("GPL-3.0-only", kind="build")))

    def test_a_copyleft_package_is_refused(self):
        for licence in ("GPL-3.0-or-later", "MIT AND GPL-3.0-only", "LGPL-2.1", None):
            with self.subTest(licence), self.assertRaises(notices.Refused):
                notices.notices(self.metadata(licence))

    def test_a_package_without_a_licence_text_is_refused(self):
        with self.assertRaises(notices.Refused):
            notices.notices(self.metadata("MIT", text=None))


if __name__ == "__main__":
    unittest.main()
