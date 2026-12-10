"""Build a player profile from an operator's connection config and approved assets."""
import argparse
import base64
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import ssl
from urllib.parse import urlsplit


def digest(path):
    h = hashlib.sha256()
    with path.open('rb') as source:
        for part in iter(lambda: source.read(1024 * 1024), b''):
            h.update(part)
    return h.hexdigest()


def validate_anticheat(policy):
    if policy is None:
        return
    def require(ok):
        if not ok:
            raise ValueError('Invalid AntiCheat policy; see docs/LAUNCHER_ANTICHEAT.md')
    def sha(value):
        return isinstance(value, str) and re.fullmatch(r'[a-fA-F0-9]{64}', value)
    require(isinstance(policy, dict))
    require(not set(policy) - {'Enabled', 'Mode', 'RequiredFiles', 'Rules', 'AllowedModuleHashes', 'CodeRegions'})
    require(type(policy.get('Enabled', False)) is bool and policy.get('Mode', 'audit') in ('audit', 'enforce'))
    for key, maximum in [('RequiredFiles', 64), ('Rules', 256), ('AllowedModuleHashes', 512), ('CodeRegions', 32)]:
        require(isinstance(policy.get(key, []), list) and len(policy.get(key, [])) <= maximum)
    names, ids = set(), set()
    for file in policy.get('RequiredFiles', []):
        require(isinstance(file, dict) and set(file) == {'Name', 'Sha256'})
        name = file['Name']
        require(isinstance(name, str) and re.fullmatch(r'[a-zA-Z0-9_-][a-zA-Z0-9_.-]{0,119}', name))
        require(name.lower().endswith('.dll') and not re.fullmatch(r'CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9]', name.split('.')[0], re.I))
        require(name.lower() not in names and sha(file['Sha256']))
        names.add(name.lower())
    for key in ('Rules', 'CodeRegions'):
        for rule in policy.get(key, []):
            fields = {'Id', 'Scope', 'Sha256'} if key == 'Rules' else {'Id', 'ExeSha256', 'Rva', 'Length', 'Sha256'}
            require(isinstance(rule, dict) and set(rule) == fields)
            identity = rule['Id']
            require(isinstance(identity, str) and re.fullmatch(r'[a-z0-9][a-z0-9-]{0,47}', identity))
            require(identity not in ids and sha(rule['Sha256']))
            ids.add(identity)
            if key == 'Rules':
                require(rule['Scope'] in ('module', 'process'))
            else:
                require(sha(rule['ExeSha256']) and type(rule['Rva']) is int and type(rule['Length']) is int)
                require(0 <= rule['Rva'] <= 0x7fffffff and 1 <= rule['Length'] <= 32768 and rule['Rva'] + rule['Length'] <= 0x80000000)
    require(all(sha(value) for value in policy.get('AllowedModuleHashes', [])))


def build(connection, client, certificate=None, public_key=None, skip_asset_hashes=False):
    allowed = {'ApiUrl', 'SettingsUrl', 'GameHost', 'BootstrapPort', 'ChannelServerId',
               'PreviousChannelServerId', 'ChannelHistory', 'MinimumLauncherVersion', 'DefaultClientDirectory', 'AntiCheat', 'DownloadTransportPolicy', 'ServerProfile', 'RegistrationUrl', 'RegistrationCertificateSha256'}
    if set(connection) - allowed:
        raise ValueError('Unknown connection fields; use launcher/server.example.json')
    if connection.get('DownloadTransportPolicy') not in (None, '', 'direct-or-cloud', 'cloud-only'):
        raise ValueError('Invalid download transport policy')
    kind = connection.get('ServerProfile')
    if kind in (None, ''):
        kind = 's5a3'
    if kind not in ('s5a3', 's5a9'):
        raise ValueError('ServerProfile must be s5a3 or s5a9')
    validate_anticheat(connection.get('AntiCheat'))
    if kind == 's5a9' and (connection.get('ChannelHistory') is not None or (connection.get('AntiCheat') or {}).get('Enabled')):
        raise ValueError('s5a9 does not support this client policy')
    registration = connection.get('RegistrationUrl') or ''
    if registration:
        u = urlsplit(registration)
        if kind != 's5a9' or u.scheme != 'https' or not u.hostname or u.username is not None or u.query or u.fragment or u.path != '/api/register':
            raise ValueError('RegistrationUrl must be an HTTPS /api/register endpoint')
    pin = connection.get('RegistrationCertificateSha256') or ''
    if pin and (not registration or not re.fullmatch(r'[a-fA-F0-9]{64}', pin)):
        raise ValueError('Invalid registration certificate fingerprint')
    api_url = connection.get('ApiUrl', '')
    if not isinstance(api_url, str):
        raise ValueError('ApiUrl must be a string')
    local_direct = kind == 's5a9' and connection['GameHost'] == '127.0.0.1' and not api_url and not registration
    api = urlsplit(api_url)
    if not local_direct and (api.scheme != 'https' or not api.hostname or api.username or api.path or api.query or api.fragment):
        raise ValueError('ApiUrl must be an HTTPS origin')
    if skip_asset_hashes and not local_direct:
        raise ValueError('--skip-asset-hashes requires s5a9 local direct mode')
    if not local_direct and (certificate is None or public_key is None):
        raise ValueError('Online profiles require --certificate and --public-key')
    host = ipaddress.ip_address(connection['GameHost'])
    if kind == 's5a9' and host.version != 4:
        raise ValueError('s5a9 requires an IPv4 game host')
    if type(connection['BootstrapPort']) is not int or type(connection['ChannelServerId']) is not int or not 1024 <= connection['BootstrapPort'] <= 65535 or not 0 <= connection['ChannelServerId'] < (2147483648 if kind == 's5a9' else 250):
        raise ValueError('Invalid bootstrap port or channel server ID')
    previous = connection.get('PreviousChannelServerId')
    if previous is not None and (type(previous) is not int or not 0 <= previous < (2147483648 if kind == 's5a9' else 250) or previous == connection['ChannelServerId']):
        raise ValueError('PreviousChannelServerId must be a distinct supported ID')
    history = connection.get('ChannelHistory')
    if history is not None:
        if history.get('WindowsCodePage') != 936 or history.get('Adapter') != 'dnf90-history-v1':
            raise ValueError('Use the tested channel history adapter and code page')
        section = base64.b64decode(history['AccountSectionBase64'], validate=True)
        if not section or len(section) > 256 or any(c in section for c in (b'\r', b'\n', b'\x00', b'[', b']')):
            raise ValueError('Supply only the approved account-section name, not a DNF.cfg file')
    minimum = connection.get('MinimumLauncherVersion', '0.2.18')
    if not re.fullmatch(r'\d+\.\d+\.\d+', minimum):
        raise ValueError('MinimumLauncherVersion needs a three-part version')
    certificate_hash, public = '', ''
    if certificate is not None:
        pem = certificate.read_text(encoding='ascii').split('-----END CERTIFICATE-----')[0] + '-----END CERTIFICATE-----'
        certificate_hash = hashlib.sha256(ssl.PEM_cert_to_DER_cert(pem)).hexdigest()
    if public_key is not None:
        public = public_key.read_text(encoding='ascii').strip()
        if 'PRIVATE KEY' in public or not public.startswith('-----BEGIN PUBLIC KEY-----'):
            raise ValueError('Pass an SPKI public key, never a signing private key')
    if kind == 's5a9':
        if (client/'DNF.exe').exists():
            raise ValueError('Use a separate s5a9 client directory')
        native = client/'D95Native.dll'
        if native.is_symlink() or not native.is_file() or not 0 < native.stat().st_size <= 16*1024*1024:
            raise ValueError('Missing or invalid D95Native.dll isolation component')
        data = native.read_bytes()
        if any(marker.encode('ascii') not in data and marker.encode('utf-16-le') not in data for marker in ('Low\\DNF95\\', 'D95 isolation:')):
            raise ValueError('D95Native.dll isolation markers are missing')
    exe, pvf = client/('ARAD.exe' if kind == 's5a9' else 'DNF.exe'), client/'Script.pvf'
    for asset in (exe, pvf):
        if not asset.is_file() or asset.stat().st_size == 0:
            raise ValueError('Missing or empty client asset: ' + asset.name)
    profile = dict(connection, ApiUrl=api_url, CertificateSha256=certificate_hash,
                   UpdatePublicKey=public, ExeSha256='' if skip_asset_hashes else digest(exe),
                   PvfSha256='' if skip_asset_hashes else digest(pvf), MinimumLauncherVersion=minimum,
                   DefaultClientDirectory=connection.get('DefaultClientDirectory', ''),
                   SettingsUrl=connection.get('SettingsUrl', api_url+'/launcher/settings.json' if api_url else ''))
    return profile


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--connection', required=True, type=Path)
    p.add_argument('--client', required=True, type=Path)
    p.add_argument('--certificate', type=Path)
    p.add_argument('--public-key', type=Path)
    p.add_argument('--skip-asset-hashes', action='store_true', help='Omit asset hashes only for s5a9 local direct mode; isolation and nonempty files remain required')
    p.add_argument('--output', required=True, type=Path)
    args = p.parse_args()
    try:
        profile = build(json.loads(args.connection.read_text(encoding='utf-8-sig')),
                        args.client, args.certificate, args.public_key, args.skip_asset_hashes)
        args.output.parent.mkdir(parents=True, exist_ok=True)
        fd = os.open(args.output, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(fd, 'w', encoding='utf-8') as dest:
            json.dump(profile, dest, ensure_ascii=False, indent=2)
            dest.write('\n')
    except (ValueError, KeyError, OSError) as error:
        p.exit(1, f'Profile preparation failed: {error}\n')
    print('Player profile prepared from the approved client and public trust material.')


if __name__ == '__main__':
    main()
