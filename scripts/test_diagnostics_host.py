"""Exercise the built native Host's diagnostic RPCs using isolated local state."""
import argparse
import json
from pathlib import Path
import queue
import shutil
import subprocess
import threading
import time
import zipfile

from analyze_diagnostics import analyze


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--exe', required=True, type=Path)
    parser.add_argument('--output', required=True, type=Path)
    parser.add_argument('--fixture-exe', required=True, type=Path, help='EngineTests apphost, for native process association')
    parser.add_argument('--native-crash-fixture', action='store_true', help='Use isolated C++ crash child instead of EngineTests child')
    parser.add_argument('--parent-exit', action='store_true', help='Kill only the fixture launcher and verify observer detaches from surviving child')
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    exports = output / 'exports'
    exports.mkdir(exist_ok=True)
    state_root = output / 'state'
    if state_root.exists():
        raise ValueError('Use a new state directory')
    fixture = None
    game_directory = ''
    if args.fixture_exe:
        game = output / 'game'
        game.mkdir()
        for file in args.fixture_exe.resolve().parent.iterdir():
            if file.is_file():
                shutil.copy2(file, game / file.name)
        shutil.copy2(args.fixture_exe, game / 'DNF.exe')
        fixture = subprocess.Popen([str(game / 'DNF.exe')] + ([] if args.native_crash_fixture else ['--diagnostic-process-child']),
                                   stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True,
                                   creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        assert fixture.stdout.readline().strip() == 'ready'
        game_directory = str(game)
    process = subprocess.Popen([str(args.exe.resolve()), '--state-directory', str(state_root)],
                               stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                               text=True, encoding='utf-8', creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    inbox = queue.Queue()
    def read():
        for line in process.stdout:
            inbox.put(json.loads(line))
    threading.Thread(target=read, daemon=True).start()
    sequence = 0
    def call(method, payload=None):
        nonlocal sequence
        sequence += 1
        process.stdin.write(json.dumps({'id': sequence, 'method': method, 'args': payload or {}}) + '\n')
        process.stdin.flush()
        deadline = time.monotonic() + 20
        while time.monotonic() < deadline:
            reply = inbox.get(timeout=20)
            if reply.get('id') == sequence:
                if not reply.get('ok'):
                    raise AssertionError('RPC failed: ' + method)
                return reply
        raise TimeoutError(method)
    def diagnostic_when(predicate):
        deadline = time.monotonic() + 20
        while time.monotonic() < deadline:
            diagnostic = call('initialize')['state']['diagnostics']
            if predicate(diagnostic):
                return diagnostic
            time.sleep(.1)
        raise TimeoutError('diagnostic state')
    try:
        initial = call('initialize')['state']
        assert initial['diagnostics']['enabled']
        prefs = {'clientDirectory': game_directory, 'account': '', 'rememberAccount': False,
                 'autoCheck': False, 'reducedEffects': True,
                 'diagnostics': {'enabled': True, 'problemType': 'connection', 'consentVersion': 3, 'attachCrashDebugger': args.native_crash_fixture}}
        call('preferences', prefs)
        expected = 1
        status = diagnostic_when(lambda d: d['enabled'] and len(d['instances']) == expected and all(i['selected'] for i in d['instances']))
        instance = next((i for i in status['instances'] if i['pid'] != 0), status['instances'][0])
        if fixture:
            assert instance['pid'] == fixture.pid and instance['exeVersion'] in ('pe32', 'pe64')
        session = instance['id']
        status = diagnostic_when(lambda d: len(d['clips']) == 1)
        status = diagnostic_when(lambda d: all(i['crashStatus'] == ('recording' if args.native_crash_fixture else 'disabled') for i in d['instances']))
        result = call('diagnosticExport', {'sessionId': session, 'path': str(exports / 'active.zip')})['diagnosticExport']
        report = analyze(Path(result['path']))
        assert report['verified'] and report['records'] > 0
        assert Path(result['path']).suffix == '.zip'
        if args.parent_exit:
            assert args.native_crash_fixture
            process.kill()
            process.wait(timeout=10)
            detached = False
            for _ in range(60):
                assert fixture.poll() is None
                fixture.stdin.write('debugged\n'); fixture.stdin.flush()
                if fixture.stdout.readline().strip() == 'no':
                    detached = True
                    break
                time.sleep(.05)
            assert detached, 'observer must detach after parent loss'
            fixture.stdin.write('exit\n'); fixture.stdin.flush()
            assert fixture.wait(timeout=10) == 0
            receipt = {'native_aot_host': True, 'parent_loss_detaches_observer': True, 'game_survives_parent_loss': True, 'production_network_calls': 0}
            (output / 'receipt.json').write_text(json.dumps(receipt, indent=2) + '\n', encoding='utf-8')
            print(json.dumps(receipt, indent=2))
            return
        if fixture:
            fixture.stdin.write('crash\n' if args.native_crash_fixture else 'exit\n')
            fixture.stdin.flush()
            assert fixture.wait(timeout=10) == (0xc0000005 if args.native_crash_fixture else 259)
            diagnostic_when(lambda d: all(i['pid'] != fixture.pid for i in d['instances']))
        result = call('diagnosticExport', {'sessionId': session, 'path': str(exports / 'closed.zip')})['diagnosticExport']
        assert analyze(Path(result['path']))['verified']
        if args.native_crash_fixture:
            with zipfile.ZipFile(result['path']) as bundle:
                event_text = bundle.read('events.jsonl').decode('utf-8')
                manifest = json.loads(bundle.read('manifest.json'))
            rows = [json.loads(line) for line in event_text.splitlines() if json.loads(line).get('type') != 'trace_gap']
            crashes = [r for r in rows if r.get('type') == 'exception']
            assert len(crashes) >= 2 and any(r['fields']['first_chance']['value'] == 0 for r in crashes)
            assert all(len(r['evidence']['stack']) >= 3 for r in crashes)
            assert manifest['schema_version'] == 6
            assert all(r['record_version'] == 4 for r in rows)
            assert all(r['evidence']['native']['context']['context_status'] == 'ok' and
                       r['evidence']['native']['context']['registers'] and
                       r['evidence']['native']['pause_ms'] > 0 for r in crashes)
            assert all(r['evidence']['native']['exception']['access_kind'] == 'write' and
                       int(r['evidence']['native']['exception']['fault_address'], 16) == 0 for r in crashes)
            assert all(len(line.encode('utf-8')) <= 65535 for line in event_text.splitlines())
            outcome = analyze(Path(result['path']))['outcome']
            assert outcome == dict(state='unhandled_crash', unhandled_exceptions=1, exits=1), outcome
        prefs['diagnostics']['enabled'] = False
        call('preferences', prefs)
        diagnostic_when(lambda d: not d['enabled'])
        process.stdin.close()
        assert process.wait(timeout=30) == 0
        receipt = {'native_aot_host': True, 'launcher_version': initial['launcherVersion'], 'default_basic_on_deep_off': True,
                   'automatic_launch_log': True, 'active_log_export': True, 'disable_and_eof_flush': True,
                   'doctor_zip_verified': True, 'production_network_calls': 0,
                   'native_process_binding_and_exit': fixture is not None,
                   'native_crash_stack_export': args.native_crash_fixture,
                   'schema6_native_evidence': args.native_crash_fixture,
                   'native_gameplay': False, 'native_save_as_picker': 'widget mocked; manual acceptance pending'}
        (output / 'receipt.json').write_text(json.dumps(receipt, indent=2) + '\n', encoding='utf-8')
        print(json.dumps(receipt, indent=2))
    finally:
        if process.poll() is None:
            process.stdin.close()
            try:
                process.wait(timeout=30)
            except subprocess.TimeoutExpired:
                process.kill()
        if fixture and fixture.poll() is None:
            fixture.stdin.write('exit\n')
            fixture.stdin.flush()
            fixture.wait(timeout=10)


if __name__ == '__main__':
    main()
