"""Profile build boundaries using synthetic assets and public trust fixtures only."""
import hashlib
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from prepare_launcher_profile import build


class ProfileTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.cert = self.root/'certificate.pem'
        self.cert.write_text('-----BEGIN CERTIFICATE-----\nZml4dHVyZQ==\n-----END CERTIFICATE-----', encoding='ascii')
        self.key = self.root/'public.pem'
        self.key.write_text('-----BEGIN PUBLIC KEY-----\nZml4dHVyZQ==\n-----END PUBLIC KEY-----', encoding='ascii')
        self.connection = dict(ApiUrl='https://players.example.test', GameHost='192.0.2.1', BootstrapPort=23100, ChannelServerId=1)
        for name in ('ARAD.exe', 'Script.pvf'):
            (self.root/name).write_bytes(('synthetic '+name).encode())
        (self.root/'D95Native.dll').write_bytes(b'MZ Low\\DNF95\\ D95 isolation:')

    def prepare(self, **fields):
        return build(dict(self.connection, **fields), self.root, self.cert, self.key)

    def test_default_and_explicit_legacy(self):
        (self.root/'DNF.exe').write_bytes(b'legacy fixture')
        for fields in ({}, {'ServerProfile':'s5a3'}, {'ServerProfile':''}):
            self.assertEqual(self.prepare(**fields)['ExeSha256'], hashlib.sha256(b'legacy fixture').hexdigest())

    def test_s5a9_approved_assets_and_registration(self):
        profile = self.prepare(ServerProfile='s5a9', ChannelServerId=300, RegistrationUrl='https://register.example.test/api/register')
        self.assertEqual(profile['ExeSha256'], hashlib.sha256((self.root/'ARAD.exe').read_bytes()).hexdigest())
        self.assertEqual(profile['ServerProfile'], 's5a9')
        self.assertNotIn('password', str(profile).lower())

    def test_invalid_profiles_and_registration(self):
        for fields in ({'ServerProfile':'S5A9'}, {'ServerProfile':False}, {'ServerProfile':'s5a9','RegistrationUrl':'http://example.test/api/register'},
                       {'ServerProfile':'s5a9','RegistrationUrl':'https://example.test/api/register?x=1'},
                       {'ServerProfile':'s5a9','RegistrationUrl':'https://@example.test/api/register'},
                       {'ServerProfile':'s5a9','RegistrationCertificateSha256':'a'*64},
                       {'ServerProfile':'s5a9','ChannelHistory':{}}, {'ServerProfile':'s5a9','AntiCheat':{'Enabled':True}},
                       {'ServerProfile':'s5a9','GameHost':'::1'}, {'ServerProfile':'s5a9','ChannelServerId':2147483648}):
            with self.subTest(fields=fields), self.assertRaises(ValueError):
                self.prepare(**fields)

    def test_isolation_and_mixed_client_rejected(self):
        native = self.root/'D95Native.dll'
        for data in (b'', b'MZ old DLL', 'Low\\DNF95\\ D95 isolation:'.encode('utf-16-le')):
            native.write_bytes(data)
            if data.startswith(b'L\x00'):
                self.prepare(ServerProfile='s5a9')
            else:
                with self.assertRaises(ValueError): self.prepare(ServerProfile='s5a9')
        (self.root/'DNF.exe').write_bytes(b'90 sentinel')
        with self.assertRaises(ValueError): self.prepare(ServerProfile='s5a9')
        self.assertEqual((self.root/'DNF.exe').read_bytes(), b'90 sentinel')

    def test_local_direct_optional_trust_and_explicit_skip(self):
        local = dict(self.connection, ServerProfile='s5a9', ApiUrl='', GameHost='127.0.0.1', RegistrationUrl='')
        pinned = build(local, self.root)
        self.assertEqual(pinned['ExeSha256'], hashlib.sha256((self.root/'ARAD.exe').read_bytes()).hexdigest())
        with patch('prepare_launcher_profile.digest', side_effect=AssertionError('hashing disabled')):
            profile = build(local, self.root, skip_asset_hashes=True)
        for key in ('ApiUrl','SettingsUrl','CertificateSha256','UpdatePublicKey','ExeSha256','PvfSha256'):
            self.assertEqual(profile[key], '')
        for changes in ({'GameHost':'192.0.2.1'}, {'GameHost':'127.0.0.2'}, {'ServerProfile':'s5a3'},
                        {'ApiUrl':'https://example.test'}, {'RegistrationUrl':'https://example.test/api/register'}):
            with self.subTest(changes=changes), self.assertRaises(ValueError):
                build(dict(local, **changes), self.root, self.cert, self.key, skip_asset_hashes=True)
        with self.assertRaises(ValueError):
            build(dict(self.connection, ServerProfile='s5a9'), self.root)

    def test_local_direct_skip_still_requires_files_and_isolation(self):
        local = dict(self.connection, ServerProfile='s5a9', ApiUrl='', GameHost='127.0.0.1')
        for name in ('ARAD.exe','Script.pvf','D95Native.dll'):
            asset = self.root/name
            raw = asset.read_bytes()
            asset.write_bytes(b'')
            with self.subTest(name=name, kind='empty'), self.assertRaises(ValueError):
                build(local, self.root, skip_asset_hashes=True)
            asset.unlink()
            with self.subTest(name=name, kind='missing'), self.assertRaises(ValueError):
                build(local, self.root, skip_asset_hashes=True)
            asset.write_bytes(raw)
        native = self.root/'D95Native.dll'
        native.write_bytes(b'MZ missing isolation')
        with self.assertRaises(ValueError): build(local, self.root, skip_asset_hashes=True)
        native.write_bytes('Low\\DNF95\\ D95 isolation:'.encode('utf-16-le'))
        build(local, self.root, skip_asset_hashes=True)
        (self.root/'DNF.exe').write_bytes(b'90 sentinel')
        with self.assertRaises(ValueError): build(local, self.root, skip_asset_hashes=True)


if __name__ == '__main__':
    unittest.main()
