"""Contract checks for the app-meta.json metadata read by the desktop frontend."""
import json
import re
import unittest
from pathlib import Path

META_PATH = Path(__file__).resolve().parent.parent / 'app-meta.json'
VERSION = re.compile(r'^\d+\.\d+\.\d+$')
CODENAMES = {'alpha', 'beta'}


class MetadataTests(unittest.TestCase):
    def load(self):
        self.assertTrue(META_PATH.is_file(), f'missing metadata file: {META_PATH}')
        meta = json.loads(META_PATH.read_text(encoding='utf-8'))
        self.assertIsInstance(meta, dict, 'app-meta.json must hold a JSON object')
        return meta

    def test_metadata_is_utf8_json_object(self):
        self.load()

    def test_name_is_non_empty_string(self):
        name = self.load().get('name')
        self.assertIsInstance(name, str)
        self.assertTrue(name.strip(), 'name must not be blank')

    def test_version_is_semver(self):
        version = self.load().get('version')
        self.assertIsInstance(version, str)
        self.assertRegex(version, VERSION)

    def test_codename_is_known(self):
        self.assertIn(self.load().get('codename'), CODENAMES)

    def test_description_is_non_empty_string(self):
        description = self.load().get('description')
        self.assertIsInstance(description, str)
        self.assertTrue(description.strip(), 'description must not be blank')
