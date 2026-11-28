"""Cold-start the installed VaultMedia package and retain device evidence locally."""
import argparse
import json
from pathlib import Path
import subprocess
import time

parser = argparse.ArgumentParser()
parser.add_argument('--adb', required=True)
parser.add_argument('--serial', required=True)
parser.add_argument('--output', default='verification/android-021')
args = parser.parse_args()
out = Path(args.output).resolve()
out.mkdir(parents=True, exist_ok=True)
package = 'com.vaultmedia.player'
component = package + '/crc64beaae6f33bab6a88.MainActivity'

def adb(*command, binary=False):
    result = subprocess.run([args.adb, '-s', args.serial, *command], capture_output=True, timeout=45)
    if result.returncode:
        raise RuntimeError(result.stderr.decode('utf-8', errors='replace'))
    return result.stdout if binary else result.stdout.decode('utf-8', errors='replace')

results = []
for cycle in range(3):
    adb('shell', 'am', 'force-stop', package)
    launch = adb('shell', 'am', 'start', '-W', '-n', component)
    time.sleep(5)
    pid = adb('shell', 'pidof', package).strip()
    if not pid.isdecimal():
        raise RuntimeError('Application exited after launch: ' + launch)
    time.sleep(3)
    if adb('shell', 'pidof', package).strip() != pid:
        raise RuntimeError('Application process restarted during startup')
    current = adb('shell', 'dumpsys', 'activity', 'activities')
    if not any(package in line for line in current.splitlines() if 'ResumedActivity' in line or 'topResumedActivity' in line):
        raise RuntimeError('VaultMedia is not the resumed foreground activity')
    log = adb('logcat', '-d', '--pid=' + pid, '-t', '1500')
    (out / f'start-{cycle + 1}.log').write_text(log, encoding='utf-8')
    if any(message in log for message in ('FATAL EXCEPTION', 'UNHANDLED EXCEPTION', 'Fatal signal', 'UnsatisfiedLinkError')):
        raise RuntimeError('Startup log contains a fatal error')
    results.append({'cycle': cycle + 1, 'pid': int(pid), 'launch': launch, 'foreground': True})
    print(f'PASS cold start {cycle + 1}: pid={pid}', flush=True)

adb('shell', 'uiautomator', 'dump', '/data/local/tmp/vaultmedia-021-ui.xml')
xml = adb('shell', 'cat', '/data/local/tmp/vaultmedia-021-ui.xml')
(out / 'ui.xml').write_text(xml, encoding='utf-8')
if f'package="{package}"' not in xml:
    raise RuntimeError('No VaultMedia controls in the captured interface')
(out / 'startup.png').write_bytes(adb('exec-out', 'screencap', '-p', binary=True))
(out / 'results.json').write_text(json.dumps({'serial': args.serial, 'cold_starts': results}, ensure_ascii=False, indent=2), encoding='utf-8')
print('PASS interface captured: ' + str(out), flush=True)
