#!/usr/bin/env python3
import argparse, json, os, secrets, shutil, subprocess, sys, time, uuid
SSH_KEY=os.environ.get('TSUBASA_PERF_SSH_KEY')
SSH_USER=os.environ.get('TSUBASA_PERF_SSH_USER','ubuntu')
# Topology is supplied only from the local environment; never commit real endpoints here.
HOSTS=json.loads(os.environ['TSUBASA_PERF_HOSTS_JSON'])
IPS=json.loads(os.environ['TSUBASA_PERF_PUBLIC_IPS_JSON'])
assert set(HOSTS)>=set(IPS) and set(HOSTS)=={'NL','E1','E2','CN','HK'}
LINKS=[('NL-E1','NL','E1'),('CN-HK','CN','HK'),('E1-E2','E1','E2'),('CN-E1','CN','E1'),('CN-NL','CN','NL'),('NL-HK','NL','HK')]
SSH=['ssh']+(['-i',SSH_KEY] if SSH_KEY else [])+['-o','BatchMode=yes','-o','ConnectTimeout=10']+(['-o','IdentitiesOnly=yes'] if SSH_KEY else [])+['-o','LogLevel=ERROR']
def ssh(host,cmd,timeout=60,input_data=None):
    if host in HOSTS: host=HOSTS[host]
    r=subprocess.run(SSH+[SSH_USER+'@'+host,cmd],input=input_data,stdout=subprocess.PIPE,stderr=subprocess.PIPE,timeout=timeout)
    return r
def check(r,what):
    if r.returncode!=0: raise RuntimeError(what+': rc=%s stderr=%s stdout=%s'%(r.returncode,r.stderr.decode(errors='replace')[-800:],r.stdout.decode(errors='replace')[-800:]))
def ensure_secret(hosts):
    pw=secrets.token_urlsafe(32)
    for h in hosts:
        r=ssh(h,"umask 077; cat > /tmp/tsubasa-perf/secret",input_data=pw.encode()); check(r,'set secret '+h)
    return pw
def start_serve(label,impl,config,port,echo):
    rs="( exec python3 /tmp/tsubasa-perf/perf_agent.py serve --impl %s --config %s --port %d --echo-port %d ) >> /tmp/tsubasa-perf/logs/serve-%s-%s.log 2>&1 < /dev/null & echo $!"%(impl,config,port,echo,impl,config)
    r=ssh(label,rs,timeout=15); check(r,'start serve '+label+' '+impl)
    pid=int(r.stdout.decode().strip().splitlines()[-1]); time.sleep(.6)
    c=ssh(label,'kill -0 %d'%pid,timeout=10)
    if c.returncode!=0: raise RuntimeError('serve died on %s %s; log: %s'%(label,impl,tail_log(label,'serve-%s-%s.log'%(impl,config))))
    return pid
def tail_log(label,name):
    r=ssh(label,'tail -c 1800 /tmp/tsubasa-perf/logs/'+name,timeout=10); return r.stdout.decode(errors='replace')
def stop_serve(label,pid):
    cmd="kill -TERM %d 2>/dev/null; for i in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15; do kill -0 %d 2>/dev/null || exit 0; sleep .2; done; kill -KILL %d 2>/dev/null; exit 0"%(pid,pid,pid)
    try: r=ssh(label,cmd,timeout=15); return r.returncode
    except Exception: return -1
def run_bench(client,server,impl,config,port,mode,extra,outdir,tag,log):
    args=['python3','perf_agent.py','bench','--impl',impl,'--config',config,'--server-ip',IPS[server],'--server-port',str(port),'--mode',mode]+extra
    cmd='cd /tmp/tsubasa-perf && '+' '.join(args)
    t0=time.time(); r=ssh(client,cmd,timeout=70); dur=round(time.time()-t0,2)
    text=r.stdout.decode(errors='replace').strip(); data=None
    for line in reversed(text.splitlines()):
        try: data=json.loads(line); break
        except Exception: continue
    rec={'link_client':client,'link_server':server,'ssh_seconds':dur,'stdout':text,'stderr':r.stderr.decode(errors='replace'),'rc':r.returncode}
    if data is not None: rec.update(data)
    fp=os.path.join(outdir,'raw',time.strftime('%Y%m%d-%H%M%S')+'-'+tag+'.json'); os.makedirs(os.path.dirname(fp),exist_ok=True); open(fp,'w',encoding='utf-8').write(json.dumps(rec,indent=2)+'\n')
    summary={k:rec.get(k) for k in ('impl','config','link_client','link_server','mode','payload','sent','received','loss_pct','goodput_mbps','actual_send_pps','actual_receive_pps','rtt_ms','client_cpu_seconds','ready_s','error')}
    summary['tag']=tag; line=json.dumps(summary,separators=(',',':')); print(line,flush=True); open(log,'a',encoding='utf-8').write(line+'\n')
    if data is None or 'error' in rec: raise RuntimeError('bench failed '+tag+' rc=%s stdout=%s stderr=%s'%(r.returncode,text[-1000:],rec['stderr'][-600:]))
    return rec
def run_link(link,client,server,configs,stages,outdir,log):
    order=tuple(os.environ.get('PERF_IMPL_ORDER','upstream,sharp').split(','))
    if set(order)!=set(('upstream','sharp')): raise RuntimeError('bad PERF_IMPL_ORDER')
    for config in configs:
        print('=== LINK %s config=%s ==='%(link,config),flush=True)
        for stage in stages:
            if stage['kind']=='ping':
                for impl in order:
                    pid=start_serve(server,impl,config,21100,21101)
                    try: run_bench(client,server,impl,config,21100,'ping',['--payload',str(stage.get('payload',64)),'--count',str(stage.get('count',30)),'--ping-warm',str(stage.get('warm',3)),'--timeout','3'],outdir,link+'-'+config+'-ping-'+impl,log)
                    finally: stop_serve(server,pid)
            elif stage['kind']=='bulk':
                for impl in order:
                    pid=start_serve(server,impl,config,21100,21101)
                    try:
                        ex=['--payload',str(stage['payload']),'--rate',str(stage['rate']),'--duration',str(stage['duration']),'--warmup',str(stage.get('warmup',1.0)),'--window',str(stage.get('window',2048))]
                        run_bench(client,server,impl,config,21100,'bulk',ex,outdir,link+'-'+config+'-bulk%d-%s'%(int(stage['rate']),impl),log)
                    finally: stop_serve(server,pid)
def cleanup(hosts):
    for h in hosts:
        r=ssh(h,'test -d /tmp/tsubasa-perf && realpath /tmp/tsubasa-perf && rm -rf /tmp/tsubasa-perf; rm -f /tmp/tsubasa-perf-bundle.tgz',timeout=20); print('cleanup',h,'rc',r.returncode,r.stdout.decode(errors='replace').strip(),flush=True)
def main():
    ap=argparse.ArgumentParser(); ap.add_argument('mode',choices=['pilot','formal','cleanup','probe-port']); ap.add_argument('--out',default='artifacts/ops/perf-pilot'); ap.add_argument('--links',default='all'); ap.add_argument('--configs',default='basic'); ap.add_argument('--set-secret',action='store_true'); ap.add_argument('--no-secret',action='store_true')
    a=ap.parse_args()
    if a.mode=='cleanup': cleanup(list(HOSTS)); return
    if a.mode=='probe-port':
        # quick reachability test of high UDP port by running upstream affordance via tunnel ping on CN-HK
        pass
    sel=LINKS if a.links=='all' else [x for x in LINKS if x[0] in a.links.split(',')]
    os.makedirs(a.out,exist_ok=True); log=os.path.join(a.out,'runs.jsonl')
    hosts=sorted(set([x[1] for x in sel]+[x[2] for x in sel]));
    if not a.no_secret: ensure_secret(hosts)
    if a.mode=='pilot':
        stages=[{'kind':'ping','payload':64,'count':25,'warm':3},{'kind':'bulk','payload':1100,'rate':500,'duration':4,'warmup':1,'window':2048}]
    if a.mode=='formal':
        # formal matrix read from env JSON for flexibility
        stages=json.loads(os.environ.get('PERF_STAGES_JSON') or '[{"kind":"ping","payload":64,"count":50,"warm":5},{"kind":"bulk","payload":1100,"rate":1000,"duration":8,"warmup":1.5,"window":2048}]')
    configs=a.configs.split(',')
    for link,c,s in sel: run_link(link,c,s,configs,stages,a.out,log)
    print('DRIVER DONE links=%d'%len(sel),flush=True)
if __name__=='__main__': main()
