#!/usr/bin/env python3
import argparse, errno, json, os, random, secrets, signal, socket, statistics, struct, subprocess, sys, threading, time, uuid
ROOT=os.path.dirname(os.path.abspath(__file__))
SHARP=os.path.join(ROOT,'bin','TsubasaSharp.Cli')
UPC=os.path.join(ROOT,'bin','upstream-client')
UPS=os.path.join(ROOT,'bin','upstream-server')
LOGDIR=os.path.join(ROOT,'logs'); os.makedirs(LOGDIR,exist_ok=True)
STOP=threading.Event()
def read_secret():
    with open(os.path.join(ROOT,'secret'),'r') as f: return f.read().strip()
def ncpu(): return len(os.sched_getaffinity(0)) if hasattr(os,'sched_getaffinity') else (os.cpu_count() or 1)
def pin(pid,cpu):
    try:
        os.sched_setaffinity(pid,{cpu})
    except Exception: pass
def flags_for(impl,config,role='client'):
    if config.endswith('-vs-basic'):
        # Exploratory screening only: compare a named Sharp profile with stock upstream basic.
        config = config[:-len('-vs-basic')] if impl=='sharp' else 'basic'
    if impl=='sharp':
        if config=='basic': return []
        if config=='default': return []
        if config=='fec8': return ['--fec','--fec-gen','16','--fec-repairs','8','--harq']
        if config=='fec12': return ['--fec','--fec-gen','16','--fec-repairs','12','--harq']
        if config=='fec8harq': return ['--fec','--fec-gen','16','--fec-repairs','8','--harq']
        if config=='fec8min': return ['--fec','--fec-gen','16','--fec-repairs','8','--harq']
        if config=='fec8noharq': return ['--fec','--fec-gen','16','--fec-repairs','8']
        if config in ('fec12min','fec12u8'): return ['--fec','--fec-gen','16','--fec-repairs','12','--harq']
        if config=='fec16u8': return ['--fec','--fec-gen','16','--fec-repairs','16','--harq']
        if config=='fec10u8': return ['--fec','--fec-gen','16','--fec-repairs','10','--harq']
        if config=='fec14u8': return ['--fec','--fec-gen','16','--fec-repairs','14','--harq']
        if config in ('fec4nh','fec6nh','fec4h','fec6h'): return ['--fec','--fec-gen','16','--fec-repairs',('4' if config.startswith('fec4') else '6')] + ([] if config.endswith('nh') else ['--harq'])
        if config=='fec11nh': return ['--fec','--fec-gen','16','--fec-repairs','11']
        if config=='fec12nh': return ['--fec','--fec-gen','16','--fec-repairs','12']
        if config=='fec13nh': return ['--fec','--fec-gen','16','--fec-repairs','13']
        if config=='enhanced': return ['--fec','--fec-gen','16','--harq','--reorder','--obfs','--obfs-prefix','tls']
        if config=='obfs': return ['--obfs','--obfs-prefix','tls']
        if config=='fec': return ['--fec','--fec-gen','16','--harq']
        if config=='reorder': return ['--reorder']
    elif impl=='upstream':
        if role=='client':
            common=['-mtu','1200','-transport','udp','-v','-window','none']
            if config=='default': return ['-mtu','1452','-transport','udp','-v']
            if config=='basic': return common+['-calibrate=false','-pmtu=false','-fec=false','-harq=false','-cc=false','-obfs=false','-look','','-paths','1','-reorder=false','-keepalive','0','-autotune','0','-report','0']
            if config=='enhanced': return common+['-calibrate=false','-pmtu=false','-fec=true','-fec-gen','16','-fec-min','1','-harq=true','-reorder=true','-keepalive','0','-obfs=true','-obfs-prefix','tls','-paths','1','-autotune','0','-report','0']
            if config in ('fec8','fec12','fec8harq'): return common+['-calibrate=false','-pmtu=false','-fec=true','-fec-gen','16','-fec-target','0.001','-harq=true','-reorder=false','-keepalive','0','-obfs=false','-paths','1','-autotune','0','-report','0']
            if config in ('fec8min','fec8noharq','fec11nh','fec12nh','fec13nh'): return common+['-calibrate=false','-pmtu=false','-fec=true','-fec-gen','16','-fec-min','8','-fec-target','0.001','-harq=true','-reorder=false','-keepalive','0','-obfs=false','-paths','1','-autotune','0','-report','0']
            if config in ('fec12min','fec12u8','fec16u8','fec10u8','fec14u8'): return common+['-calibrate=false','-pmtu=false','-fec=true','-fec-gen','16','-fec-min',('12' if config=='fec12min' else '8'),'-fec-target','0.001','-harq=true','-reorder=false','-keepalive','0','-obfs=false','-paths','1','-autotune','0','-report','0']
            if config=='obfs': return common+['-calibrate=false','-pmtu=false','-fec=false','-harq=false','-reorder=false','-keepalive','0','-obfs=true','-obfs-prefix','tls','-paths','1','-autotune','0','-report','0']
            if config=='fec': return common+['-calibrate=false','-pmtu=false','-fec=true','-fec-gen','16','-fec-min','1','-harq=true','-reorder=false','-keepalive','0','-obfs=false','-paths','1','-autotune','0','-report','0']
            if config=='reorder': return common+['-calibrate=false','-pmtu=false','-fec=false','-harq=false','-reorder=true','-keepalive','0','-obfs=false','-paths','1','-autotune','0','-report','0']
        else:
            common=['-mtu','1200','-transport','udp','-v','-window','none','-workers','1']
            if config=='default': return ['-mtu','1452','-transport','udp','-v','-workers','1']
            if config=='basic': return common+['-fec=false','-harq=false','-cc=false','-obfs=false','-reorder=false']
            if config=='enhanced': return common+['-fec=true','-fec-gen','16','-fec-min','1','-harq=true','-obfs=true','-obfs-prefix','tls','-reorder=true']
            if config in ('fec8','fec12','fec8harq'): return common+['-fec=true','-fec-gen','16','-fec-target','0.001','-harq=true','-obfs=false','-reorder=false']
            if config in ('fec8min','fec8noharq','fec11nh','fec12nh','fec13nh'): return common+['-fec=true','-fec-gen','16','-fec-min','8','-fec-target','0.001','-harq=true','-obfs=false','-reorder=false']
            if config in ('fec12min','fec12u8','fec16u8','fec10u8','fec14u8'): return common+['-fec=true','-fec-gen','16','-fec-min',('12' if config=='fec12min' else '8'),'-fec-target','0.001','-harq=true','-obfs=false','-reorder=false']
            if config=='obfs': return common+['-fec=false','-harq=false','-obfs=true','-obfs-prefix','tls','-reorder=false']
            if config=='fec': return common+['-fec=true','-fec-gen','16','-fec-min','1','-harq=true','-obfs=false','-reorder=false']
            if config=='reorder': return common+['-fec=false','-harq=false','-obfs=false','-reorder=true']
    raise ValueError('unknown impl/config/role '+impl+'/'+config+'/'+role)
def client_cmd(impl,config,listen,server):
    if impl=='sharp': return [SHARP,'client','--listen',listen,'--server',server]+flags_for(impl,config,'client')
    return [UPC,'-listen',listen,'-server',server]+flags_for(impl,config,'client')
def server_cmd(impl,config,port,echo):
    if impl=='sharp': return [SHARP,'server','--listen','0.0.0.0:'+str(port),'--upstream','127.0.0.1:'+str(echo)]+flags_for(impl,config,'server')
    return [UPS,'-listen',':'+str(port),'-upstream','127.0.0.1:'+str(echo)]+flags_for(impl,config,'server')
def cpu_ticks(pid):
    try:
        s=open('/proc/%d/stat'%pid).read(); rest=s.rsplit(') ',1)[1].split(); return (int(rest[11])+int(rest[12]))/os.sysconf('SC_CLK_TCK')
    except Exception: return None
def wait_established(proc,path,timeout=25):
    t0=time.monotonic()
    while time.monotonic()-t0<timeout:
        if proc.poll() is not None: raise RuntimeError('client exited code %r; log tail: %s'%(proc.returncode,tail(path)))
        try: txt=open(path,errors='replace').read()
        except FileNotFoundError: txt=''
        if ('established' in txt) or ('tunnel up' in txt) or ('session established' in txt): return time.monotonic()-t0
        time.sleep(.05)
    raise RuntimeError('client not established in %ss; log tail: %s'%(timeout,tail(path)))
def wait_ready(proc,path,timeout=25):
    t0=time.monotonic()
    while time.monotonic()-t0<timeout:
        if proc.poll() is not None: raise RuntimeError('client exited code %r; log tail: %s'%(proc.returncode,tail(path)))
        try: txt=open(path,errors='replace').read()
        except FileNotFoundError: txt=''
        if 'ready listen=' in txt: return time.monotonic()-t0
        time.sleep(.05)
    raise RuntimeError('client not ready in %ss; log tail: %s'%(timeout,tail(path)))
def trigger_lazy_client(sock,timeout=20):
    # Sharp CLI opens its tunnel lazily on the first application datagram. Wait for its ready line,
    # then send one uniquely tagged datagram from the measuring socket until it is echoed and drain it.
    marker=b'TSBTRIGGER-%d'%random.randrange(1<<60)
    deadline=time.monotonic()+timeout; next_send=0.0
    while time.monotonic()<deadline:
        now=time.monotonic()
        if now>=next_send:
            try: sock.send(marker)
            except OSError: pass
            next_send=now+1.0
        try:
            sock.settimeout(max(.02,min(.2,deadline-time.monotonic())))
            data=sock.recv(65535)
            if data==marker: return True
        except socket.timeout: pass
    raise RuntimeError('lazy Sharp client did not echo trigger within %ss'%timeout)
def tail(path,n=1200):
    try: return open(path,errors='replace').read()[-n:]
    except Exception: return ''
def start_echo(port,stats,host='127.0.0.1'):
    s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM); s.setsockopt(socket.SOL_SOCKET,socket.SO_REUSEADDR,1)
    for opt in ('SO_RCVBUF','SO_SNDBUF'):
        try: s.setsockopt(socket.SOL_SOCKET,getattr(socket,opt),4*1024*1024)
        except Exception: pass
    s.bind((host,port)); s.settimeout(.2)
    def loop():
        while not STOP.is_set():
            try: data,addr=s.recvfrom(65535)
            except socket.timeout: continue
            except OSError: break
            try:
                s.sendto(data,addr); stats['packets']+=1; stats['bytes']+=len(data)
            except OSError: stats['send_errors']+=1
    t=threading.Thread(target=loop,daemon=True); t.start(); return s,t
def cmd_serve(a):
    if ncpu()>=2: pin(0,0)
    pw=read_secret(); env=os.environ.copy(); env['TSUBASA_PASSWORD']=pw
    stats={'packets':0,'bytes':0,'send_errors':0}; es,_=start_echo(a.echo_port,stats)
    log=os.path.join(LOGDIR,'server-%s-%s.log'%(a.impl,a.config)); lf=open(log,'ab')
    cmd=server_cmd(a.impl,a.config,a.port,a.echo_port); lf.write(('cmd=%r\n'%cmd).encode()); lf.flush()
    p=subprocess.Popen(cmd,stdin=subprocess.DEVNULL,stdout=lf,stderr=lf,env=env,start_new_session=False)
    if ncpu()>=2: pin(p.pid,1)
    open(os.path.join(ROOT,'server-%s.pid'%a.impl),'w').write(str(p.pid))
    def onterm(signum,frame): STOP.set()
    signal.signal(signal.SIGTERM,onterm); signal.signal(signal.SIGINT,onterm)
    try:
        while not STOP.is_set() and p.poll() is None: STOP.wait(.2)
        if p.poll() is not None: print('server exited early',p.returncode,flush=True)
    finally:
        STOP.set(); es.close()
        if p.poll() is None:
            p.terminate()
            try: p.wait(3)
            except subprocess.TimeoutExpired: p.kill(); p.wait(2)
        print(json.dumps({'serve':True,'impl':a.impl,'config':a.config,'echo':stats,'server_exit':p.returncode}),flush=True)
def cmd_echo_public(a):
    stats={'packets':0,'bytes':0,'send_errors':0}; es,_=start_echo(a.port,stats,host='0.0.0.0'); print('echo-ready port=%d'%a.port,flush=True)
    def onterm(signum,frame): STOP.set()
    signal.signal(signal.SIGTERM,onterm); signal.signal(signal.SIGINT,onterm)
    try:
        while not STOP.is_set(): STOP.wait(.2)
    finally: es.close(); print(json.dumps({'echo':stats}),flush=True)
def free_udp_port():
    s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM); s.bind(('127.0.0.1',0)); p=s.getsockname()[1]; s.close(); return p
def percentile(xs,p):
    if not xs: return None
    a=sorted(xs); k=(len(a)-1)*p; f=int(k); c=min(f+1,len(a)-1); return round(a[f]+(a[c]-a[f])*(k-f),4)
def rtt_summary(xs):
    if not xs: return {'n':0}
    return {'n':len(xs),'min_ms':round(min(xs),4),'mean_ms':round(statistics.fmean(xs),4),'p50_ms':percentile(xs,.5),'p95_ms':percentile(xs,.95),'p99_ms':percentile(xs,.99),'max_ms':round(max(xs),4)}
def run_ping(sock,payload,count,timeout,warm):
    fmt='!Q'; fill=bytes((i*37+11)&255 for i in range(payload-8)); seq=0
    for _ in range(warm):
        seq+=1; buf=struct.pack(fmt,seq)+fill; sock.send(buf)
        try: sock.recv(65535)
        except socket.timeout: pass
    sock.settimeout(timeout); rtts=[]; lost=0
    for i in range(count):
        seq+=1; buf=struct.pack(fmt,seq)+fill; t=time.monotonic_ns(); sock.send(buf); ok=False; deadline=time.monotonic()+timeout
        while time.monotonic()<deadline:
            try: data=sock.recv(65535)
            except socket.timeout: break
            if len(data)>=8:
                rseq=struct.unpack_from('!Q',data,0)[0]
                if rseq==seq and len(data)==payload: ok=True; break
        if ok: rtts.append((time.monotonic_ns()-t)/1e6)
        else: lost+=1
    return rtts,lost
def traffic(sock,payload,rate,duration,window,record=True,warm=False):
    interval=1.0/rate; buf=bytearray(payload); fill=bytes((i*37+11)&255 for i in range(max(0,payload-8))); buf[8:]=fill[:payload-8]
    outstanding={}; sent=0; recv=0; recv_bytes=0; duplicates=0; invalid=0; rtts=[]; seq0=random.randrange(1,1<<32); seq=seq0; skipped=0
    t0=time.monotonic(); end=t0+duration; next_send=t0
    # Integer packet budget eliminates floating accumulation drift (3000 vs 3001).
    # Both implementations must be offered exactly the same number of requests.
    target_packets=int(round(duration*rate))
    sock.setblocking(False)
    while True:
        now=time.monotonic()
        # Every slot whose scheduled time lies inside the offered-load window must be
        # emitted even if draining replies made the scheduler cross `end`. Otherwise the
        # measurement generator silently offers less load to whichever CLI replies faster.
        if sent>=target_packets and not outstanding: break
        if now>end+4.0: break
        while len(outstanding)<window and sent<target_packets:
            if now<next_send: break
            seq+=1; struct.pack_into('!Q',buf,0,seq)
            try: sock.send(buf); outstanding[seq]=time.monotonic_ns(); sent+=1
            except BlockingIOError: break
            next_send+=interval
        if sent>=target_packets and outstanding:
            timeout=min(.05,max(0,end+4.0-now))
        else: timeout=max(0,min(next_send,end+.1)-now)
        import select
        r,_,_=select.select([sock],[],[],timeout)
        if r:
            while True:
                try: data=sock.recv(65535)
                except BlockingIOError: break
                if len(data)!=payload: invalid+=1; continue
                rseq=struct.unpack_from('!Q',data,0)[0]
                ts=outstanding.pop(rseq,None)
                if ts is None:
                    if seq0<rseq<=seq: duplicates+=1
                    else: invalid+=1
                    continue
                recv+=1; recv_bytes+=len(data); rtts.append((time.monotonic_ns()-ts)/1e6)
    elapsed=time.monotonic()-t0; sock.setblocking(True)
    # Throughput is bytes delivered per fixed active measurement window. Waiting up to 4s for
    # stragglers after the offered-load window must not inflate elapsed and penalize goodput.
    # The offered-load window length is fixed; using a slightly variable elapsed
    # time made identical 3000/3000 lossless runs differ by 0.02% from float timing.
    active=float(duration)
    return {'sent':sent,'received':recv,'received_bytes':recv_bytes,'unreceived_at_end':len(outstanding),'duplicates':duplicates,'invalid':invalid,'rtt_ms':rtt_summary(rtts) if record else {'n':len(rtts)},'actual_send_pps':round(sent/max(active,1e-9),2),'actual_receive_pps':round(recv/max(active,1e-9),2),'goodput_mbps':round(recv_bytes*8/max(active,1e-9)/1e6,4),'loss_pct':round((sent-recv)*100.0/max(sent,1),4),'elapsed_s':round(elapsed,4),'active_s':round(active,4),'target_pps':rate,'window':window,'payload':payload}
def cmd_bench(a):
    ncpu_=ncpu()
    if ncpu_>=2: pin(0,0)
    pw=read_secret(); env=os.environ.copy(); env['TSUBASA_PASSWORD']=pw
    lp=free_udp_port(); run=uuid.uuid4().hex[:8]; lpstr='127.0.0.1:%d'%lp; sp=a.server_ip+':'+str(a.server_port)
    log=os.path.join(LOGDIR,'client-%s-%s-%s.log'%(a.impl,a.config,run)); lf=open(log,'ab')
    cmd=client_cmd(a.impl,a.config,lpstr,sp); lf.write(('cmd=%r\n'%cmd).encode()); lf.flush()
    p=subprocess.Popen(cmd,stdin=subprocess.DEVNULL,stdout=lf,stderr=lf,env=env)
    if ncpu_>=2: pin(p.pid,1)
    s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM)
    for opt in ('SO_RCVBUF','SO_SNDBUF'):
        try: s.setsockopt(socket.SOL_SOCKET,getattr(socket,opt),4*1024*1024)
        except Exception: pass
    s.bind(('127.0.0.1',0)); s.connect(('127.0.0.1',lp)); s.settimeout(3.0)
    out={'utc':time.strftime('%Y-%m-%dT%H:%M:%SZ',time.gmtime()),'impl':a.impl,'config':a.config,'mode':a.mode,'payload':a.payload,'client_pinned_cpu':'1' if ncpu_>=2 else '0','harness_pinned_cpu':'0','ncpu':ncpu_,'pid':p.pid}; cpu0=cpu_ticks(p.pid); tready=0
    try:
        t_start=time.monotonic()
        if a.impl=='sharp':
            wait_ready(p,log); time.sleep(.15); trigger_lazy_client(s)
        wait_established(p,log); tready=time.monotonic()-t_start; time.sleep(.25); s.settimeout(3.0)
        if a.mode=='ping':
            xs,lost=run_ping(s,a.payload,a.count,a.timeout,a.ping_warm)
            out.update({'rtt_ms':rtt_summary(xs),'sent':a.count+a.ping_warm,'received':len(xs)+a.ping_warm,'lost':lost,'loss_pct':round(lost*100.0/a.count,4)})
        else:
            if a.warmup>0: traffic(s,a.payload,a.rate,a.warmup,a.window,False)
            out['result']=traffic(s,a.payload,a.rate,a.duration,a.window,True)
            out.update(out['result'])
        out['ready_s']=round(tready,3)
    except Exception as e:
        out['error']=str(e); out['log_tail']=tail(log,2000)
    finally:
        s.close(); cpu1=cpu_ticks(p.pid) if p.poll() is None else None
        if p.poll() is None:
            p.terminate()
            try: p.wait(3)
            except subprocess.TimeoutExpired: p.kill(); p.wait(2)
        lf.close(); out['client_cpu_seconds']=round((cpu1-cpu0),4) if cpu1 is not None and cpu0 is not None else None; out['log_file']=os.path.basename(log); out['client_exit']=p.returncode
    print(json.dumps(out,separators=(',',':')))
def main():
    ap=argparse.ArgumentParser(); sub=ap.add_subparsers(dest='cmd',required=True)
    s=sub.add_parser('serve'); s.add_argument('--impl',required=True,choices=['sharp','upstream']); s.add_argument('--config',required=True); s.add_argument('--port',type=int,required=True); s.add_argument('--echo-port',type=int,required=True); s.set_defaults(func=cmd_serve)
    b=sub.add_parser('bench'); b.add_argument('--impl',required=True,choices=['sharp','upstream']); b.add_argument('--config',required=True); b.add_argument('--server-ip',required=True); b.add_argument('--server-port',type=int,required=True); b.add_argument('--mode',choices=['ping','bulk'],default='bulk'); b.add_argument('--payload',type=int,default=1100); b.add_argument('--rate',type=float,default=1000); b.add_argument('--duration',type=float,default=8); b.add_argument('--warmup',type=float,default=1.5); b.add_argument('--window',type=int,default=2048); b.add_argument('--count',type=int,default=50); b.add_argument('--ping-warm',type=int,default=5); b.add_argument('--timeout',type=float,default=3.0); b.set_defaults(func=cmd_bench)
    e=sub.add_parser('echo'); e.add_argument('--port',type=int,required=True); e.set_defaults(func=cmd_echo_public)
    a=ap.parse_args(); a.func(a)
if __name__=='__main__': main()
