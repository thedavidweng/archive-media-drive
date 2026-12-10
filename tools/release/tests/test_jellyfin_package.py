import hashlib
import json
import shutil
import subprocess
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
RELEASE = ROOT / "tools/release"
SOURCE = ROOT / "plugins/jellyfin/manifest.json"


class JellyfinReleaseTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name)
        self.template = self.root / "template.json"
        self.original = SOURCE.read_bytes()
        self.template.write_bytes(self.original)
        self.entry = json.loads(self.original)[0]["versions"][0]
        self.tag = "jellyfin-v" + self.entry["version"]
        self.dist = self.root / "dist"
        self.dist.mkdir()
        self.zip = self.dist / f"ArchiveMediaDrive.Jellyfin-{self.tag}.zip"
        self.manifest = self.dist / f"ArchiveMediaDrive.Jellyfin-{self.tag}.manifest.json"
        with zipfile.ZipFile(self.zip, "w") as archive:
            archive.writestr("example.txt", "synthetic release bytes")

    def generate(self, asset=None, output=None):
        return subprocess.run(
            [sys.executable, RELEASE / "update_jellyfin_manifest.py", self.tag,
             asset or self.zip, self.template, output or self.manifest],
            capture_output=True,
            text=True,
        )

    def test_release_manifest_matches_jellyfin_checksum_contract(self):
        run = self.generate()
        self.assertEqual(run.returncode, 0, run.stderr)
        entry = json.loads(self.manifest.read_bytes())[0]["versions"][0]
        self.assertEqual(entry["version"], self.entry["version"])
        self.assertEqual(entry["targetAbi"], self.entry["targetAbi"])
        self.assertRegex(entry["checksum"], r"^[0-9a-f]{32}$")
        self.assertEqual(entry["checksum"], hashlib.md5(self.zip.read_bytes(), usedforsecurity=False).hexdigest())
        self.assertTrue(entry["sourceUrl"].endswith(f"/releases/download/{self.tag}/{self.zip.name}"))
        self.assertRegex(entry["timestamp"], r"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$")
        self.assertEqual(self.template.read_bytes(), self.original)
        self.assertEqual([self.entry[key] for key in ("checksum", "sourceUrl", "timestamp")], ["", "", ""])

    def test_rejects_wrong_version_and_wrong_asset_name(self):
        wrong = self.generate(asset=self.dist / "wrong.zip")
        self.assertIn("filename do not match", wrong.stderr)
        data = json.loads(self.original)
        data[0]["versions"][0]["version"] = "99999.1.1"
        self.template.write_text(json.dumps(data))
        mismatch = self.generate()
        self.assertNotEqual(mismatch.returncode, 0)
        self.assertIn("version does not match tag", mismatch.stderr)
        self.assertFalse(self.manifest.exists())

    def test_rejects_missing_or_invalid_zip_and_template_overwrite(self):
        self.zip.unlink()
        for payload in (None, b"not a ZIP"):
            if payload is not None:
                self.zip.write_bytes(payload)
            self.assertNotEqual(self.generate().returncode, 0)
            self.assertFalse(self.manifest.exists())
        same = self.generate(output=self.template)
        self.assertNotEqual(same.returncode, 0)
        self.assertEqual(self.template.read_bytes(), self.original)

    def test_dist_bundle_has_sha256_sums_without_a_publish_checkout(self):
        generated = self.generate()
        self.assertEqual(generated.returncode, 0, generated.stderr)
        sbom = self.dist / "release.sbom.json"
        sbom.write_text("{}")
        subprocess.run([sys.executable, RELEASE / "generate_checksums.py"], cwd=self.root, check=True)
        copied = shutil.copytree(self.dist, self.root / "fresh-publish-workspace")
        sums = dict((name, digest) for digest, name in (
            line.split("  ", 1) for line in (copied / "sha256sums.txt").read_text().splitlines()
        ))
        self.assertEqual(set(sums), {self.zip.name, self.manifest.name, sbom.name})
        for name, digest in sums.items():
            self.assertEqual(hashlib.sha256((copied / name).read_bytes()).hexdigest(), digest)
