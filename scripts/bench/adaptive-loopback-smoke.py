import os, socket, subprocess, sys, threading, time, pathlib, secrets, shutil
ROOT=pathlib.Path(__file__).resolve().parents[2]
DLL=str(ROOT/'src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll')
DOTNET=os.environ.get('DOTNET') or shutil.which('dotnet') or str(pathlib.Path.home()/'.dotnet'/'dotnet.exe')
OUT=ROOT/'artifacts'/'adaptive-smoke'; OUT.mkdir(parents=True, exist_ok=True)
def free_port():
    s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM); s.bind(('127.0.0.1',0)); p=s.getsockname()[1]; s.close(); return p
def wait_log(path,needle,timeout):
    end=time.time()+timeout
    while time.time()<end:
        if path.exists() and needle in path.read_text(errors='replace'): return True
        time.sleep(.05)
    return False
class Echo:
    def __init__(self,port):
        self.s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM); self.s.bind(('127.0.0.1',port)); self.s.settimeout(.2); self.stop=False
        self.t=threading.Thread(target=self.run,daemon=True); self.t.start()
    def run(self):
        while not self.stop:
            try: d,a=self.s.recvfrom(65535); self.s.sendto(d,a)
            except socket.timeout: pass
            except OSError: break
    def close(self): self.stop=True; self.s.close(); self.t.join(1)
class DropProxy:
    def __init__(self,listen,server,drop_every=10,drop_mods=(0,1,2),grace=8):
        self.s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM); self.s.bind(('127.0.0.1',listen)); self.s.settimeout(.2); self.server=('127.0.0.1',server); self.client=None; self.stop=False; self.c=0; self.sv=0; self.dropped=0; self.drop_mods=set(drop_mods); self.drop_every=drop_every; self.grace=grace; self.mods_cycle=[(i%self.drop_every) in self.drop_mods for i in range(self.drop_every)]
        self.t=threading.Thread(target=self.run,daemon=True); self.t.start()
    def run(self):
        while not self.stop:
            try: d,a=self.s.recvfrom(65535)
            except socket.timeout: continue
            except OSError: break
            if a==self.server:
                if self.client is None: continue
                drop=self.sv>=self.grace and self.mods_cycle[(self.sv-self.grace)%self.drop_every]; self.sv+=1
                if drop: self.dropped+=1; continue
                self.s.sendto(d,self.client)
            else:
                self.client=a
                drop=self.c>=self.grace and self.mods_cycle[(self.c-self.grace)%self.drop_every]; self.c+=1
                if drop: self.dropped+=1; continue
                self.s.sendto(d,self.server)
    def close(self): self.stop=True; self.s.close(); self.t.join(1)
def run_case(name,lossy,drop_mods=(0,1,2)):
    srv_port=free_port(); echo_port=free_port(); cli_listen=free_port()
    if lossy:
        edge_port=free_port(); edge=DropProxy(edge_port,srv_port,drop_mods=drop_mods); target=edge_port
    else: edge=None; target=srv_port
    echo=Echo(echo_port)
    pw=secrets.token_hex(12)
    env=dict(os.environ); env['TSUBASA_PASSWORD']=pw
    slog=OUT/f'{name}-server.log'; clog=OUT/f'{name}-client.log'
    sf=open(slog,'w',encoding='utf-8'); cf=open(clog,'w',encoding='utf-8')
    procs=[]
    try:
        srv=subprocess.Popen([DOTNET,DLL,'server','--listen',f'127.0.0.1:{srv_port}','--upstream',f'127.0.0.1:{echo_port}'],stdout=sf,stderr=subprocess.STDOUT,env=env); procs.append(srv)
        cli=subprocess.Popen([DOTNET,DLL,'client','--listen',f'127.0.0.1:{cli_listen}','--server',f'127.0.0.1:{target}'],stdout=cf,stderr=subprocess.STDOUT,env=env); procs.append(cli)
        assert wait_log(slog,'ready listen=',20), 'server not ready'
        assert wait_log(clog,'ready listen=',20), 'client not ready'
        app=socket.socket(socket.AF_INET,socket.SOCK_DGRAM); app.bind(('127.0.0.1',0)); app.settimeout(.2)
        payload=b'adaptive-smoke-payload-1100:'+b'x'*(1100-28)
        echoed=0; deadline=time.time()+(18 if lossy else 15); last=0; i=0; trig=0
        while time.time()<deadline:
            if time.time()-last>=.12: app.sendto(payload+bytes([i&255]),('127.0.0.1',cli_listen)); last=time.time(); i+=1
            try:
                d,_=app.recvfrom(65535); echoed+=1
            except socket.timeout: pass
            sl=slog.read_text(errors='replace'); cl=clog.read_text(errors='replace')
            trig=sl.count('adaptive fec enabled')+cl.count('adaptive fec enabled')
            requests=sl.count('adaptive fec requested')+cl.count('adaptive fec requested')
            if lossy and trig>=2 and requests>=1: break
            if not lossy and echoed>=3 and 'adaptive probe quiet after 2 consecutive clean rounds' in cl and 'adaptive probe quiet after 2 consecutive clean rounds' in sl:
                time.sleep(0.5); break
        app.close()
        sl=slog.read_text(errors='replace'); cl=clog.read_text(errors='replace')
        print(f'CASE {name} echoed={echoed} trig={trig} proxy_dropped={edge.dropped if edge else 0} server_ready={"adaptive=on" in sl} client_ready={"adaptive=on" in cl}')
        for line in (sl+cl).splitlines():
            if 'adaptive' in line: print('  LOG',line)
        if lossy: assert trig>=2, 'both peers did not latch adaptive FEC (trigger or peer activation)'
        else: assert trig==0 and 'adaptive probe quiet after 2 consecutive clean rounds' in cl and 'adaptive probe quiet after 2 consecutive clean rounds' in sl and echoed>=3, 'lossless path did not pause probes after two clean rounds'
    finally:
        for p in procs:
            if p.poll() is None: p.terminate()
        for p in procs:
            try: p.wait(4)
            except subprocess.TimeoutExpired: p.kill(); p.wait(2)
        sf.close(); cf.close(); echo.close()
        if edge: edge.close()
run_case('lossless',False)
# Let the first 8 packets per direction (handshake) through, then drop 50% per direction:
# severe enough to cross the 50% reply threshold and latch FEC/HARQ.
run_case('lossy',True,(0,1,2,3,4))
print('ADAPTIVE_SMOKE_PASS')
