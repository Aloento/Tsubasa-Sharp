import json, os, sys, statistics as st
from collections import defaultdict

src=sys.argv[1]; out=sys.argv[2]; os.makedirs(out,exist_ok=True)
links=['NL-E1','CN-HK','E1-E2','CN-E1','CN-NL','NL-HK']
rows=[]
for r in ('r1','r2','r3'):
    for line in open(os.path.join(src,r,'runs.jsonl'),encoding='utf-8'):
        d=json.loads(line); d['round']=r; rows.append(d)
assert len(rows)==72,len(rows)
# Commit-safe raw observations: retain all numeric fields, strip SSH wrappers/stdout/stderr.
raw_rows=[]
KEEP=['utc','impl','config','mode','payload','sent','received','received_bytes','loss_pct','goodput_mbps','actual_send_pps','actual_receive_pps','target_pps','active_s','elapsed_s','unreceived_at_end','duplicates','invalid','rtt_ms','client_cpu_seconds','ready_s','window','client_pinned_cpu','harness_pinned_cpu','ncpu','client_exit','error']
for r in ('r1','r2','r3'):
    for fn in sorted(os.listdir(os.path.join(src,r,'raw'))):
        if not fn.endswith('.json'): continue
        d=json.load(open(os.path.join(src,r,'raw',fn),encoding='utf-8'))
        q={k:d[k] for k in KEEP if k in d}; q['round']=r; raw_rows.append(q)
assert len(raw_rows)==72,len(raw_rows)
with open(os.path.join(out,'raw-results.jsonl'),'w',encoding='utf-8') as f:
    for d in raw_rows: f.write(json.dumps(d,separators=(',',':'))+'\n')

with open(os.path.join(out,'runs.jsonl'),'w',encoding='utf-8') as f:
    for d in rows: f.write(json.dumps(d,separators=(',',':'))+'\n')
idx={(d['link_client']+'-'+d['link_server'],d['round'],d['config'],d['mode'],d['impl']):d for d in rows}
def med(vals): return round(st.median(vals),4)
agg={}
for link in links:
    a={}
    for impl in ('upstream','sharp'):
        p=[idx[(link,r,'basic','ping',impl)] for r in ('r1','r2','r3')]
        b=[idx[(link,r,'basic','bulk',impl)] for r in ('r1','r2','r3')]
        a[impl]=dict(
            ping_loss_pct=[x['loss_pct'] for x in p],
            ping_p50_ms=[x['rtt_ms']['p50_ms'] for x in p], ping_p95_ms=[x['rtt_ms']['p95_ms'] for x in p], ping_p99_ms=[x['rtt_ms']['p99_ms'] for x in p],
            ping_p50_median_ms=med([x['rtt_ms']['p50_ms'] for x in p]), ping_p95_median_ms=med([x['rtt_ms']['p95_ms'] for x in p]), ping_p99_median_ms=med([x['rtt_ms']['p99_ms'] for x in p]), ping_loss_median_pct=med([x['loss_pct'] for x in p]),
            bulk_goodput_mbps=[x['goodput_mbps'] for x in b], bulk_goodput_median_mbps=med([x['goodput_mbps'] for x in b]),
            bulk_send_pps=[x['actual_send_pps'] for x in b], bulk_receive_pps=[x['actual_receive_pps'] for x in b],
            bulk_loss_pct=[x['loss_pct'] for x in b], bulk_loss_median_pct=med([x['loss_pct'] for x in b]),
            bulk_p50_ms=[x['rtt_ms']['p50_ms'] for x in b], bulk_p95_ms=[x['rtt_ms']['p95_ms'] for x in b], bulk_p99_ms=[x['rtt_ms']['p99_ms'] for x in b],
            bulk_p50_median_ms=med([x['rtt_ms']['p50_ms'] for x in b]), bulk_p95_median_ms=med([x['rtt_ms']['p95_ms'] for x in b]), bulk_p99_median_ms=med([x['rtt_ms']['p99_ms'] for x in b]),
            client_cpu_seconds=[x['client_cpu_seconds'] for x in b], client_cpu_median_s=med([x['client_cpu_seconds'] for x in b]), ready_s=[x['ready_s'] for x in b], ready_median_s=med([x['ready_s'] for x in b]),
            sent=[x['sent'] for x in b], received=[x['received'] for x in b])
    u,s=a['upstream'],a['sharp']
    ratio=round(s['bulk_goodput_median_mbps']/u['bulk_goodput_median_mbps'],6)
    a['ratio']=dict(bulk_goodput=ratio,goodput_pct=round(ratio*100,2),ping_p50_s_over_u=round(s['ping_p50_median_ms']/u['ping_p50_median_ms'],4),ping_p95_s_over_u=round(s['ping_p95_median_ms']/u['ping_p95_median_ms'],4),bulk_p50_s_over_u=round(s['bulk_p50_median_ms']/u['bulk_p50_median_ms'],4),bulk_p95_s_over_u=round(s['bulk_p95_median_ms']/u['bulk_p95_median_ms'],4),bulk_loss_delta_pp=round(s['bulk_loss_median_pct']-u['bulk_loss_median_pct'],4),ping_loss_delta_pp=round(s['ping_loss_median_pct']-u['ping_loss_median_pct'],4))
    a['verdict']=dict(goodput_ge_upstream=ratio>=1.0,ping_p50_le_upstream=s['ping_p50_median_ms']<=u['ping_p50_median_ms'],bulk_p50_le_upstream=s['bulk_p50_median_ms']<=u['bulk_p50_median_ms'])
    agg[link]=a
json.dump(agg,open(os.path.join(out,'aggregate.json'),'w',encoding='utf-8'),indent=2)
print('LINK | goodput up/sharp/ratio | ping p50 up/sharp | bulk p50 up/sharp | bulk p95 up/sharp | loss up/sharp')
for link in links:
    a=agg[link];u,s=a['upstream'],a['sharp'];r=a['ratio']
    print(f"{link:6s} | {u['bulk_goodput_median_mbps']:.4f}/{s['bulk_goodput_median_mbps']:.4f}/{r['bulk_goodput']:.4f} | {u['ping_p50_median_ms']:.2f}/{s['ping_p50_median_ms']:.2f} | {u['bulk_p50_median_ms']:.2f}/{s['bulk_p50_median_ms']:.2f} | {u['bulk_p95_median_ms']:.2f}/{s['bulk_p95_median_ms']:.2f} | {u['bulk_loss_median_pct']:.2f}/{s['bulk_loss_median_pct']:.2f}")