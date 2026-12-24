#!/usr/bin/env python3
"""Independent end-to-end harness for the M3 local SOCKS5-over-v2 stream slice.

Starts the built TsubasaSharp.Cli in relay + socks5 modes, then uses real TCP
clients and echo targets. No implementation internals are imported.
"""
from __future__ import annotations
import argparse, json, os, socket, struct, subprocess, sys, threading, time, traceback
import secrets
from pathlib import Path


def free_port(family=socket.AF_INET):
    s = socket.socket(family, socket.SOCK_STREAM)
    s.bind(('127.0.0.1' if family == socket.AF_INET else '::1', 0))
    p = s.getsockname()[1]
    s.close()
    return p


def recv_exact(sock, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise EOFError(f'EOF after {len(buf)}/{n} bytes')
        buf.extend(chunk)
    return bytes(buf)


class EchoTarget(threading.Thread):
    """Real TCP echo target. mode=stream echoes as it reads; mode=eof waits for
    client half-close before replying. Binds IPv4 and (when possible) IPv6 on the
    same port so the domain target can resolve to either family."""
    def __init__(self, port, mode='stream'):
        super().__init__(daemon=True)
        self.mode = mode
        self.port = port
        self.stop_flag = threading.Event()
        self.listeners = []
        self.connections = 0
        self.bytes_in = 0
        self.bytes_out = 0
        self.errors = []
        self.lock = threading.Lock()
        for fam, addr in ((socket.AF_INET, '127.0.0.1'), (socket.AF_INET6, '::1')):
            try:
                ls = socket.socket(fam, socket.SOCK_STREAM)
                if fam == socket.AF_INET6:
                    ls.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_V6ONLY, 1)
                ls.bind((addr, port))
                ls.listen(64)
                ls.settimeout(0.2)
                self.listeners.append(ls)
            except OSError as ex:
                if fam == socket.AF_INET:
                    raise
                self.errors.append(f'ipv6 bind unavailable: {ex}')

    def run(self):
        threads = []
        while not self.stop_flag.is_set():
            for ls in self.listeners:
                try:
                    c, _ = ls.accept()
                except socket.timeout:
                    continue
                except OSError:
                    if self.stop_flag.is_set():
                        break
                    raise
                t = threading.Thread(target=self.serve, args=(c,), daemon=True)
                t.start(); threads.append(t)
        for ls in self.listeners:
            try: ls.close()
            except OSError: pass
        for t in threads:
            t.join(timeout=2)

    def serve(self, c):
        total_in = total_out = 0
        try:
            c.settimeout(30)
            if self.mode == 'stream':
                while True:
                    data = c.recv(65536)
                    if not data: break
                    total_in += len(data); c.sendall(data); total_out += len(data)
            else:
                chunks = []
                while True:
                    data = c.recv(65536)
                    if not data: break
                    chunks.append(data); total_in += len(data)
                payload = b''.join(chunks)
                if payload:
                    c.sendall(payload); total_out += len(payload)
            try: c.shutdown(socket.SHUT_WR)
            except OSError: pass
        except OSError as ex:
            with self.lock: self.errors.append(f'{type(ex).__name__}: {ex}')
        finally:
            with self.lock:
                self.connections += 1; self.bytes_in += total_in; self.bytes_out += total_out
            try: c.close()
            except OSError: pass

    def stop(self):
        self.stop_flag.set()
        for ls in self.listeners:
            try: ls.close()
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


def wait_ready(procs, socks_port, timeout=20.0):
    deadline = time.time() + timeout
    last_err = None
    while time.time() < deadline:
        for p in procs:
            if not p.alive():
                raise RuntimeError(f'{p.name} exited early code={p.p.returncode}; logs:\n{p.text()[-3000:]}')
        try:
            s = socket.create_connection(('127.0.0.1', socks_port), timeout=0.25)
            s.close()
            return
        except OSError as ex:
            last_err = ex
            time.sleep(0.1)
    raise RuntimeError(f'SOCKS5 listener not ready on {socks_port}: {last_err}; logs:\n' + '\n'.join(p.name + ':\n' + p.text()[-1200:] for p in procs))


def socks5_connect(host, port, target, target_port, atyp=None, timeout=10.0):
    s = socket.create_connection((host, port), timeout=timeout)
    s.settimeout(timeout)
    s.sendall(b'\x05\x01\x00')
    greeting = recv_exact(s, 2)
    if greeting != b'\x05\x00':
        s.close(); raise RuntimeError(f'greeting rejected: {greeting.hex()}')
    if atyp is None:
        atyp = socket.AF_INET6 if ':' in target else (3 if not _is_ipv4(target) else 1)
    if atyp == 1: addr = socket.inet_aton(target)
    elif atyp == 4: addr = socket.inet_pton(socket.AF_INET6, target)
    else:
        raw = target.encode('utf-8')
        if not 0 < len(raw) <= 255: raise ValueError('bad domain length')
        addr = bytes([len(raw)]) + raw
    s.sendall(b'\x05\x01\x00' + bytes([atyp]) + addr + struct.pack('!H', target_port))
    head = recv_exact(s, 4)
    if head[0] != 5: s.close(); raise RuntimeError(f'bad SOCKS reply version {head.hex()}')
    rep = head[1]
    if head[3] == 1: bnd = socket.inet_ntoa(recv_exact(s, 4))
    elif head[3] == 4: bnd = socket.inet_ntop(socket.AF_INET6, recv_exact(s, 16))
    elif head[3] == 3:
        n = recv_exact(s, 1)[0]; bnd = recv_exact(s, n).decode(errors='replace')
    else: s.close(); raise RuntimeError(f'bad BND ATYP {head.hex()}')
    bnd_port = struct.unpack('!H', recv_exact(s, 2))[0]
    if rep != 0:
        s.close(); return rep, None, (bnd, bnd_port)
    return rep, s, (bnd, bnd_port)


def _is_ipv4(host):
    try: socket.inet_aton(host); return True
    except OSError: return False


def payload_for(n, seed):
    # Deterministic non-repeating-ish bytes to catch ordering/duplication bugs.
    block = bytes(((i * 73 + seed * 29 + 11) & 0xFF) for i in range(4096))
    return (block * ((n + len(block) - 1) // len(block)))[:n]


def echo_once(socks_port, target, target_port, payload, atyp=None, timeout=30.0):
    rep, s, bnd = socks5_connect('127.0.0.1', socks_port, target, target_port, atyp=atyp, timeout=timeout)
    if rep != 0: return False, f'CONNECT rejected REP={rep:#04x}'
    s.settimeout(timeout)
    send_err = []
    def send():
        try:
            view = memoryview(payload)
            for off in range(0, len(payload), 32768): s.sendall(view[off:off + 32768])
            s.shutdown(socket.SHUT_WR)
        except Exception as ex: send_err.append(repr(ex))
    t = threading.Thread(target=send, daemon=True); t.start()
    received = bytearray()
    while len(received) <= len(payload):
        try: chunk = s.recv(65536)
        except socket.timeout: s.close(); return False, f'timeout after {len(received)}/{len(payload)} bytes'
        if not chunk: break
        received.extend(chunk)
    try: s.close()
    except OSError: pass
    t.join(timeout=5)
    if send_err: return False, f'sender error: {send_err[0]}'
    if bytes(received) != payload: return False, f'mismatch received={len(received)} expected={len(payload)}'
    return True, f'{len(payload)} bytes exact echo via {target}:{target_port} (bnd={bnd[0]}:{bnd[1]})'


def run_scenarios(a):
    cli = str(Path(a.cli_dll).resolve())
    log_dir = Path(a.log_dir); log_dir.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ); env['TSUBASA_DEBUG'] = '1'
    relay_port = free_port()
    socks_port = free_port()
    echo_port = free_port()
    eof_port = free_port()
    echo = EchoTarget(echo_port, 'stream'); eof_echo = EchoTarget(eof_port, 'eof')
    echo.start(); eof_echo.start()
    procs = []
    results = []
    def record(name, ok, detail):
        results.append({'name': name, 'pass': bool(ok), 'detail': detail})
        print(('PASS ' if ok else 'FAIL ') + name + ': ' + detail, flush=True)
    try:
        relay_cmd = [a.dotnet, cli, 'relay', '--listen', f'127.0.0.1:{relay_port}', '--password', a.password]
        socks_cmd = [a.dotnet, cli, 'socks5', '--listen', f'127.0.0.1:{socks_port}', '--server', f'127.0.0.1:{relay_port}', '--password', a.password]
        if a.obfs:
            relay_cmd += ['--obfs', '--obfs-prefix', a.obfs_prefix]
            socks_cmd += ['--obfs', '--obfs-prefix', a.obfs_prefix]
        relay = Proc('relay', relay_cmd, log_dir, env); procs.append(relay)
        socks = Proc('socks5', socks_cmd, log_dir, env); procs.append(socks)
        wait_ready(procs, socks_port, timeout=a.startup_timeout)
        for name, target, port, n, atyp in [
            ('v4-1B', '127.0.0.1', echo_port, 1, 1),
            ('v4-1024B', '127.0.0.1', echo_port, 1024, 1),
            ('v4-64KiB', '127.0.0.1', echo_port, 65536, 1),
            ('v4-1MiB', '127.0.0.1', echo_port, 1048576, 1),
            ('domain-8KiB', 'localhost', echo_port, 8192, 3),
            ('half-close-128KiB', '127.0.0.1', eof_port, 131072, 1),
        ]:
            try:
                ok, detail = echo_once(socks_port, target, port, payload_for(n, len(name)), atyp=atyp)
            except Exception as ex:
                ok, detail = False, f'{type(ex).__name__}: {ex}'
            record('echo-' + name, ok, detail)
        # Concurrent connections across one mux/session.
        conc_results = [None] * 8
        def worker(i):
            try:
                conc_results[i] = echo_once(socks_port, '127.0.0.1', echo_port, payload_for(131072, 100 + i))
            except Exception as ex:
                conc_results[i] = (False, f'{type(ex).__name__}: {ex}')
        ts = [threading.Thread(target=worker, args=(i,)) for i in range(8)]
        for t in ts: t.start()
        for t in ts: t.join(timeout=60)
        bad = [conc_results[i] for i in range(8) if not conc_results[i] or not conc_results[i][0]]
        record('concurrent-8x128KiB', not bad, 'all 8 exact' if not bad else f'failures={bad[:2]}')
        # Refused target: expect nonzero REP, then prove tunnel still works.
        closed_port = free_port()
        try:
            rep, s, _ = socks5_connect('127.0.0.1', socks_port, '127.0.0.1', closed_port, atyp=1)
            if s is not None: s.close()
            record('refused-target-reply', rep != 0, f'REP={rep:#04x} for closed port {closed_port}')
        except Exception as ex:
            record('refused-target-reply', False, f'{type(ex).__name__}: {ex}')
        try:
            ok, detail = echo_once(socks_port, '127.0.0.1', echo_port, payload_for(2048, 7))
        except Exception as ex:
            ok, detail = False, f'{type(ex).__name__}: {ex}'
        record('post-refusal-echo', ok, detail)
        # Abrupt RST during transfer, then prove proxy stays alive.
        try:
            rep, s, _ = socks5_connect('127.0.0.1', socks_port, '127.0.0.1', echo_port, atyp=1)
            if rep == 0 and s is not None:
                s.sendall(payload_for(32768, 55))
                s.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack('HH', 1, 0))
                s.close()
            time.sleep(0.3)
            ok, detail = echo_once(socks_port, '127.0.0.1', echo_port, payload_for(4096, 8))
            record('abrupt-reset-recovery', rep == 0 and ok, f'after RST: {detail}')
        except Exception as ex:
            record('abrupt-reset-recovery', False, f'{type(ex).__name__}: {ex}')
        for p in procs:
            record('process-alive-' + p.name, p.alive(), f'pid={p.p.pid}')
    except Exception as ex:
        record('harness-fatal', False, f'{type(ex).__name__}: {ex}')
        traceback.print_exc()
    finally:
        for p in procs: p.stop()
        echo.stop(); eof_echo.stop()
    summary = {
        'kind': 'm4-obfs-socks5-over-v2-e2e' if a.obfs else 'm3-socks5-over-v2-e2e', 'pass': all(r['pass'] for r in results) and len(results) > 0,
        'checks': len(results), 'passed': sum(1 for r in results if r['pass']), 'results': results,
        'edition': ('M4 obfs first slice + provisional TSMS/1; not upstream streams interop and not G3' if a.obfs else 'PROVISIONAL C# stream slice; not upstream streams interop and not G3'),
        'obfs': {'enabled': bool(a.obfs), 'prefix': a.obfs_prefix if a.obfs else None},
        'target': {'connections': echo.connections + eof_echo.connections, 'bytes_in': echo.bytes_in + eof_echo.bytes_in, 'bytes_out': echo.bytes_out + eof_echo.bytes_out, 'errors': echo.errors + eof_echo.errors},
        'cli_dll': cli, 'log_dir': str(log_dir.resolve()),
    }
    Path(a.output).parent.mkdir(parents=True, exist_ok=True)
    Path(a.output).write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding='utf-8')
    print(f'M3_PROXY_RESULT {"PASS" if summary["pass"] else "FAIL"} checks={summary["checks"]} passed={summary["passed"]}', flush=True)
    return 0 if summary['pass'] else 1


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--dotnet', default=str(Path.home() / '.dotnet' / 'dotnet.exe'))
    ap.add_argument('--cli-dll', required=True)
    ap.add_argument('--log-dir', required=True)
    ap.add_argument('--output', required=True)
    ap.add_argument('--password', default=os.environ.get("TSUBASA_TEST_PASSWORD") or secrets.token_urlsafe(24))
    ap.add_argument('--startup-timeout', type=float, default=25.0)
    ap.add_argument('--obfs', action='store_true')
    ap.add_argument('--obfs-prefix', default='random', choices=['random', 'none', 'tls'])
    a = ap.parse_args()
    return run_scenarios(a)


if __name__ == '__main__':
    sys.exit(main())
