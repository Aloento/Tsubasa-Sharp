#!/usr/bin/env python3
"""M4 obfs slice interop: our obfuscated v2 UDP peer against upstream Go binaries."""
from __future__ import annotations
import argparse, hashlib, json, os, platform, re, socket, subprocess, sys, threading, time, traceback
import secrets
from pathlib import Path

SIZES = [1, 64, 1100, 1300, 3000, 9000]

def free_udp_port():
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.bind(('127.0.0.1', 0))
    port = s.getsockname()[1]
    s.close()
    return port

def payload_for(n, seed):
    block = bytes(((i * 59 + seed * 31 + 17) & 0xFF) for i in range(256))
    return (block * ((n + 255) // 256))[:n]

def sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        for chunk in iter(lambda: f.read(1 << 20), b''):
            h.update(chunk)
    return h.hexdigest()

class Echo(threading.Thread):
    def __init__(self):
        super().__init__(daemon=True)
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(('127.0.0.1', 0))
        self.sock.settimeout(0.2)
        self.port = self.sock.getsockname()[1]
        self.stop_flag = threading.Event()
        self.received = 0
        self.sent = 0
        self.errors = []
    def run(self):
        while not self.stop_flag.is_set():
            try:
                data, addr = self.sock.recvfrom(65535)
            except socket.timeout:
                continue
            except OSError as ex:
                if not self.stop_flag.is_set(): self.errors.append(str(ex))
                break
            try:
                self.sock.sendto(data, addr)
                self.received += 1; self.sent += 1
            except OSError as ex:
                self.errors.append(str(ex))
    def stop(self):
        self.stop_flag.set()
        try: self.sock.close()
        except OSError: pass
        self.join(timeout=3)

class Proc:
    def __init__(self, name, cmd, log_dir, env):
        self.name = name
        self.stdout_path = log_dir / f'{name}.out.log'
        self.stderr_path = log_dir / f'{name}.err.log'
        self._out = open(self.stdout_path, 'wb')
        self._err = open(self.stderr_path, 'wb')
        self.p = subprocess.Popen(cmd, stdout=self._out, stderr=self._err, env=env)
    def alive(self): return self.p.poll() is None
    def text(self):
        try:
            return self.stdout_path.read_text(errors='replace') + self.stderr_path.read_text(errors='replace')
        except OSError: return ''
    def stop(self):
        if self.p.poll() is None:
            self.p.terminate()
            try: self.p.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.p.kill(); self.p.wait(timeout=5)
        try: self._out.close(); self._err.close()
        except OSError: pass

def wait_for(procs, pattern, timeout_ms):
    deadline = time.time() + timeout_ms / 1000.0
    rx = re.compile(pattern, re.S)
    last = None
    while time.time() < deadline:
        for p in procs:
            if not p.alive():
                raise RuntimeError(f'{p.name} exited early code={p.p.returncode}; tail:\n{p.text()[-2500:]}')
        for p in procs:
            m = rx.search(p.text())
            if m: return m.group(0)
        time.sleep(0.05)
    raise RuntimeError(f'timeout waiting for /{pattern}/; tails:\n' + '\n'.join(p.name + ':\n' + p.text()[-1200:] for p in procs))

def probe_echo(port, n, seed, timeout=10.0):
    expected = payload_for(n, seed)
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.settimeout(timeout)
    try:
        s.sendto(expected, ('127.0.0.1', port))
        got, _ = s.recvfrom(65535)
        if got != expected:
            return False, f'size={n} mismatch got={len(got)} expected={n}'
        return True, f'size={n} exact-once'
    except socket.timeout:
        return False, f'size={n} timeout after {timeout}s'
    finally:
        s.close()

def run_scenario(spec, a, env, log_dir):
    sid = spec['id']
    results = []
    procs = []
    echo = Echo(); echo.start()
    def record(name, ok, detail):
        results.append({'name': name, 'pass': bool(ok), 'detail': detail})
        print(('PASS ' if ok else 'FAIL ') + name + ': ' + detail, flush=True)
    try:
        wire = free_udp_port(); app = free_udp_port()
        up_server = str(Path(a.upstream_dir) / 'tsubasa-server.exe')
        up_client = str(Path(a.upstream_dir) / 'tsubasa-client.exe')
        if spec['server'] == 'upstream':
            server_cmd = [up_server, '-listen', f'127.0.0.1:{wire}', '-upstream', f'127.0.0.1:{echo.port}', '-window', 'none', '-password', a.password, '-v', '-fec=false', '-obfs=true', '-obfs-prefix', spec['server_prefix']]
            server_ready = r'tsubasa-server.*window'
        else:
            server_cmd = [a.dotnet, a.cli_dll, 'server', '--basic', '--listen', f'127.0.0.1:{wire}', '--upstream', f'127.0.0.1:{echo.port}', '--password', a.password]
            if spec.get('server_prefix'): server_cmd += ['--obfs', '--obfs-prefix', spec['server_prefix']]
            server_ready = r'tsubasa-sharp server: ready listen=[^\r\n]*'
        server = Proc(sid + '-server', server_cmd, log_dir, env); procs.append(server)
        wait_for([server], server_ready, 15000)
        if spec['client'] == 'upstream':
            client_cmd = [up_client, '-listen', f'127.0.0.1:{app}', '-server', f'127.0.0.1:{wire}', '-window', 'none', '-calibrate=false', '-pmtu=false', '-fec=false', '-reorder=false', '-keepalive', '0', '-paths', '1', '-obfs=' + ('true' if spec.get('client_prefix') else 'false'), '-password', a.password, '-v']
            if spec.get('client_prefix'): client_cmd += ['-obfs-prefix', spec['client_prefix']]
            client_ready = r'tsubasa-client: .*->'
        else:
            client_cmd = [a.dotnet, a.cli_dll, 'client', '--basic', '--listen', f'127.0.0.1:{app}', '--server', f'127.0.0.1:{wire}', '--password', a.password]
            if spec.get('client_prefix'): client_cmd += ['--obfs', '--obfs-prefix', spec['client_prefix']]
            client_ready = r'tsubasa-sharp client: ready listen=[^\r\n]*'
        client = Proc(sid + '-client', client_cmd, log_dir, env); procs.append(client)
        wait_for([client], client_ready, 15000)
        # Our side's ready line must explicitly show the intended obfs mode (or off for negative cases).
        our = client if spec['client'] == 'our' else server
        our_text = our.text()
        want = 'TlsRecord' if ((spec['client'] == 'our' and spec.get('client_prefix') == 'tls') or (spec['server'] == 'our' and spec.get('server_prefix') == 'tls')) else ('Random' if ((spec['client'] == 'our' and spec.get('client_prefix')) or (spec['server'] == 'our' and spec.get('server_prefix'))) else 'off')
        record(sid + '-ready-log', f'obfs={want}' in our_text, f'expected obfs={want} in our ready log')
        if spec.get('expect_echo', True):
            for i, n in enumerate(SIZES):
                ok, detail = probe_echo(app, n, i + 1)
                record(f'{sid}-echo-{n}', ok, detail)
        else:
            ok, detail = probe_echo(app, 64, 77, timeout=a.negative_timeout)
            record(sid + '-no-echo', not ok and 'timeout' in detail, detail)
            record(sid + '-processes-alive', server.alive() and client.alive(), 'both processes still alive after negative probe')
    except Exception as ex:
        record(sid + '-fatal', False, f'{type(ex).__name__}: {ex}')
        traceback.print_exc()
    finally:
        for p in procs: p.stop()
        echo.stop()
        if echo.errors: record(sid + '-echo-errors', False, str(echo.errors[:2]))
    return results, echo

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--dotnet', default=str(Path.home() / '.dotnet' / 'dotnet.exe'))
    ap.add_argument('--cli-dll', required=True)
    ap.add_argument('--upstream-dir', required=True)
    ap.add_argument('--log-dir', required=True)
    ap.add_argument('--output', required=True)
    ap.add_argument('--password', default=os.environ.get("TSUBASA_TEST_PASSWORD") or secrets.token_urlsafe(24))
    ap.add_argument('--commit', default='unknown')
    ap.add_argument('--cli-sha256', default='')
    ap.add_argument('--negative-timeout', type=float, default=2.0)
    a = ap.parse_args()
    log_dir = Path(a.log_dir); log_dir.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ); env['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'; env['DOTNET_NOLOGO'] = '1'; env['TSUBASA_DEBUG'] = '1'
    scenarios = [
        {'id': 'A-ourclient-tls-upstreamserver-none', 'server': 'upstream', 'server_prefix': 'none', 'client': 'our', 'client_prefix': 'tls', 'expect_echo': True},
        {'id': 'B-ourclient-random-upstreamserver-tls', 'server': 'upstream', 'server_prefix': 'tls', 'client': 'our', 'client_prefix': 'none', 'expect_echo': True},
        {'id': 'C-upstreamclient-tls-ourserver-random', 'server': 'our', 'server_prefix': 'random', 'client': 'upstream', 'client_prefix': 'tls', 'expect_echo': True},
        {'id': 'D-upstreamclient-none-ourserver-tls', 'server': 'our', 'server_prefix': 'tls', 'client': 'upstream', 'client_prefix': 'none', 'expect_echo': True},
        {'id': 'N1-plain-ourclient-obfuscated-upstreamserver', 'server': 'upstream', 'server_prefix': 'none', 'client': 'our', 'client_prefix': None, 'expect_echo': False},
        {'id': 'N2-plain-upstreamclient-obfuscated-ourserver', 'server': 'our', 'server_prefix': 'random', 'client': 'upstream', 'client_prefix': None, 'expect_echo': False},
    ]
    all_results = []; echos = []
    for spec in scenarios:
        print('=== ' + spec['id'] + ' ===', flush=True)
        res, echo = run_scenario(spec, a, env, log_dir)
        all_results.extend(res); echos.append(echo)
    checks = len(all_results); passed = sum(1 for r in all_results if r['pass'])
    upstream_dir = Path(a.upstream_dir)
    summary = {
        'kind': 'm4-obfs-upstream-interop', 'pass': passed == checks and checks > 0,
        'checks': checks, 'passed': passed, 'results': all_results, 'sizes': SIZES,
        'edition': 'M4 obfs first slice only; not look/QUIC, not padding, not full M4, not G6/G7/G11',
        'environment': {'os': platform.platform(), 'python': sys.version.split()[0], 'dotnet': a.dotnet, 'commit': a.commit, 'cli_dll': str(Path(a.cli_dll).resolve()), 'cli_sha256': a.cli_sha256 or sha256(a.cli_dll), 'upstream_server_sha256': sha256(str(upstream_dir / 'tsubasa-server.exe')), 'upstream_client_sha256': sha256(str(upstream_dir / 'tsubasa-client.exe'))},
        'log_dir': str(log_dir.resolve()), 'note': 'Loopback only. Positive scenarios mix random/none and TLS prefixes in both directions; negative scenarios assert plain peers get no echo through obfs-only peers.'
    }
    Path(a.output).parent.mkdir(parents=True, exist_ok=True)
    Path(a.output).write_text(json.dumps(summary, indent=2, ensure_ascii=False), encoding='utf-8')
    print(f'M4_OBFS_INTEROP_RESULT {"PASS" if summary["pass"] else "FAIL"} checks={checks} passed={passed}', flush=True)
    return 0 if summary['pass'] else 1

if __name__ == '__main__':
    sys.exit(main())
