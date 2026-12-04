"""Exercise Doctor RPCs on a NativeAOT Host built with a loopback-only fixture profile."""
import argparse
import json
from pathlib import Path
import queue
import subprocess
import threading
import time
import zipfile

from analyze_diagnostics import analyze


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--exe', type=Path, required=True)
    parser.add_argument('--profile', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    profile = json.loads(args.profile.read_text(encoding='utf-8-sig'))
    if profile['GameHost'] != '127.0.0.1' or not profile['ApiUrl'].startswith('https://127.0.0.1:'):
        raise ValueError('This regression accepts loopback-only profiles')
    output = args.output.resolve(); output.mkdir(parents=True, exist_ok=False)
    exe = str(args.exe.resolve())
    flags = getattr(subprocess, 'CREATE_NO_WINDOW', 0)
    invalid = subprocess.run([exe, '--doctor-fix', 'invalid'], capture_output=True, timeout=10, creationflags=flags)
    assert invalid.returncode == 2
    process = subprocess.Popen([exe, '--state-directory', str(output/'state')], stdin=subprocess.PIPE,
        stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8', creationflags=flags)
    inbox = queue.Queue()
    def read():
        for line in process.stdout: inbox.put(json.loads(line))
    threading.Thread(target=read, daemon=True).start()
    sequence = 0
    def call(method, **args):
        nonlocal sequence
        sequence += 1
        process.stdin.write(json.dumps(dict(id=sequence,method=method,args=args))+'\n'); process.stdin.flush()
        while True:
            reply = inbox.get(timeout=15)
            if reply.get('id') == sequence: return reply
    try:
        initial = call('initialize'); assert initial['ok']
        started = time.monotonic(); scanned = call('doctorRun')
        assert scanned['ok'] and time.monotonic()-started < 4
        report = scanned['state']['doctor']
        assert not report['running'] and len(report['cards']) == 12
        assert len({c['id'] for c in report['cards']}) == 12
        injected = call('doctorFix', action='clean_cache', confirmed=True, command='not-executed')
        assert not injected['ok']
        unknown = call('doctorFix', action='arbitrary', confirmed=True)
        assert not unknown['ok']
        denied = call('doctorFix', action='close_processes', confirmed=True, confirmationId='not-issued')
        assert denied['ok'] and not denied['doctorFix']['succeeded']
        target = output/'doctor.zip'
        exported = call('doctorExportBundle', path=str(target)); assert exported['ok']
        checked = analyze(target); assert checked['verified'] and checked['schema_version'] == 6
        with zipfile.ZipFile(target) as archive:
            exported_report = json.loads(archive.read('doctor-report.json'))
            assert exported_report['scanId'] == report['scanId']
            assert all(r['confirmationId'] is None for r in exported_report['repairs'])
            assert 'mac_key' not in archive.read('doctor-report.json').decode()
        (output/'receipt.json').write_text(json.dumps(dict(checks=8,scan_cards=12,export_verified=True),indent=2),encoding='utf-8')
        print('PASS 8 NativeAOT Doctor RPC checks; loopback fixture only')
    finally:
        process.stdin.close()
        try: process.wait(timeout=20)
        except subprocess.TimeoutExpired: process.kill(); process.wait(timeout=5)


if __name__ == '__main__': main()
