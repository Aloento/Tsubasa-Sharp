#!/usr/bin/env python3
"""Reference generator for StreamFec wire vectors.

Independent Python implementation of the documented upstream stream FEC
equations (GF(256) with polynomial 0x11D; mixed splitmix64 coefficient rows;
two-byte big-endian length prefix per source; repairSeed(0, r)). The non-mixed
mode of the same layout is checked against the upstream-generated
tests/TsubasaSharp.Crypto.Tests/Vectors/fec-upstream-kat.json before vectors
are written."""
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
OUT = Path(__file__).resolve().parent / 'stream-fec-kat.json'

EXP = [0] * 512
LOG = [0] * 256
x = 1
for i in range(255):
    EXP[i] = x
    LOG[x] = i
    x <<= 1
    if x & 0x100:
        x ^= 0x11D
for i in range(255, 512):
    EXP[i] = EXP[i - 255]

def mul(a, b):
    if a == 0 or b == 0:
        return 0
    return EXP[LOG[a] + LOG[b]]

def inv(a):
    return EXP[255 - LOG[a]]

def repair_seed(gen, r):
    mask = (1 << 64) - 1
    z = ((gen << 32) | (r & 0xFFFFFFFF)) & mask
    z = ((z ^ (z >> 33)) * 0xFF51AFD7ED558CCD) & mask
    z = ((z ^ (z >> 33)) * 0xC4CEB9FE1A85EC53) & mask
    z ^= z >> 33
    return z & 0xFFFFFFFF

def coefficients(seed, n, mixed):
    out = []
    if not mixed:
        mask = (1 << 64) - 1
        s = ((seed << 1) | 1) & mask
        for _ in range(n):
            s ^= (s << 13) & mask
            s ^= s >> 7
            s ^= (s << 17) & mask
            c = s & 0xFF
            out.append(c if c else 1)
        return out
    mask = (1 << 64) - 1
    lo7 = 0x7F7F7F7F7F7F7F7F
    x = (seed * 0x9E3779B97F4A7C15) & mask
    while len(out) < n:
        x = (x + 0x9E3779B97F4A7C15) & mask
        z = x
        z = ((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9) & mask
        z = ((z ^ (z >> 27)) * 0x94D049BB133111EB) & mask
        z ^= z >> 31
        zero = (~((((z & lo7) + lo7) & mask) | z | lo7)) & mask
        v = (z | (zero >> 7)) & mask
        for j in range(8):
            if len(out) < n:
                out.append((v >> (8 * j)) & 0xFF)
    return out

def symbol(src, e):
    sym = bytearray(e)
    sym[0] = len(src) >> 8
    sym[1] = len(src) & 0xFF
    sym[2:2 + len(src)] = src
    return sym

def repair(srcs, r, gen=0, mixed=True, start_r=0):
    e = max(len(s) + 2 for s in srcs)
    seed = repair_seed(gen, start_r + r)
    coeffs = coefficients(seed, len(srcs), mixed)
    coded = bytearray(e)
    for s, c in zip(srcs, coeffs):
        sym = symbol(s, e)
        if c == 0:
            continue
        for i in range(e):
            coded[i] ^= mul(c, sym[i])
    return seed, bytes(coded)

def rebuild(have, reps, e, mixed=True):
    k = len(have)
    missing = [i for i, p in enumerate(have) if p is None]
    m = len(missing)
    if m == 0:
        return list(have)
    basis = []  # (pivot, normalized row, full coeffs, coded)
    for seed, coded in reps:
        if len(coded) != e:
            continue
        full = coefficients(seed, k, mixed)
        row = [full[i] for i in missing]
        red = list(row)
        for pivot, brow, _, _ in basis:
            f = red[pivot]
            if f:
                red = [a ^ mul(f, b) for a, b in zip(red, brow)]
        col = next((t for t, v in enumerate(red) if v), None)
        if col is None:
            continue
        scale = inv(red[col])
        red = [mul(v, scale) for v in red]
        basis.append((col, red, full, coded))
        if len(basis) == m:
            break
    if len(basis) < m:
        return None
    picked = basis[:m]
    a = [[c[i] for i in missing] for _, _, c, _ in picked]
    rhs = []
    for _, _, full, coded in picked:
        cur = bytearray(coded)
        for i, p in enumerate(have):
            c = full[i]
            if p is None or c == 0:
                continue
            sym = symbol(p, e)
            for j in range(e):
                cur[j] ^= mul(c, sym[j])
        rhs.append(cur)
    for col in range(m):
        sel = next(r for r in range(col, m) if a[r][col])
        if sel != col:
            a[col], a[sel] = a[sel], a[col]
            rhs[col], rhs[sel] = rhs[sel], rhs[col]
        scale = inv(a[col][col])
        a[col] = [mul(v, scale) for v in a[col]]
        rhs[col] = bytearray(mul(scale, v) for v in rhs[col])
        for r in range(m):
            if r != col and a[r][col]:
                f = a[r][col]
                a[r] = [x ^ mul(f, y) for x, y in zip(a[r], a[col])]
                rhs[r] = bytearray(x ^ mul(f, y) for x, y in zip(rhs[r], rhs[col]))
    out = list(have)
    for t, idx in enumerate(missing):
        n = (rhs[t][0] << 8) | rhs[t][1]
        if n + 2 > e:
            return None
        out[idx] = bytes(rhs[t][2:2 + n])
    return out

def check_non_mixed_golden():
    gold = json.loads((ROOT / 'tests/TsubasaSharp.Crypto.Tests/Vectors/fec-upstream-kat.json').read_text())
    assert gold['generation'] == 0
    srcs = [bytes.fromhex(h) for h in gold['sourcesHex']]
    for r, (seed_hex, rep_hex) in enumerate(zip(gold['seeds'], gold['repairsHex'])):
        seed, coded = repair(srcs, r, gen=gold['generation'], mixed=False)
        assert seed == seed_hex, (r, seed, seed_hex)
        assert coded.hex() == rep_hex, ('repair mismatch', r)
    have = list(srcs)
    have[1] = None
    have[5] = None
    reps = [(gold['seeds'][r], bytes.fromhex(gold['repairsHex'][r])) for r in (0, 1, 3)]
    got = rebuild(have, reps, len(reps[0][1]), mixed=False)
    assert got is not None and got[1] == srcs[1] and got[5] == srcs[5]

def dump_cases():
    cases = []
    def add(name, srcs_hex, repair_indices, drop=()):
        srcs = [bytes.fromhex(h) for h in srcs_hex]
        seeds = []
        repairs = []
        for r in repair_indices:
            seed, coded = repair(srcs, r)
            seeds.append(seed)
            repairs.append(coded.hex())
        case = {'name': name, 'sourcesHex': srcs_hex, 'repairIndices': list(repair_indices),
                'seeds': seeds, 'repairsHex': repairs, 'symbolLength': len(bytes.fromhex(repairs[0]))}
        if drop:
            have = [None if i in drop else p for i, p in enumerate(srcs)]
            reps = [(seeds[i], bytes.fromhex(repairs[i])) for i in range(len(repairs))]
            got = rebuild(have, reps, case['symbolLength'])
            assert got is not None, name
            case['dropped'] = list(drop)
            case['recoveredHex'] = {str(i): got[i].hex() for i in drop}
        cases.append(case)
    # Own-part halves of 3 packets, mirroring a striped stream packet.
    own = [
        bytes([1, 0, 5, 1, 1, 0, 3]) + b'abc',
        bytes([2, 2, 1, 0, 6, 7]) + bytes(range(40)),
        bytes([3, 1, 5, 1, 3, 0, 1, 1]) + b'hello world',
    ]
    halves = []
    for b in own:
        h = (len(b) + 1) // 2
        halves += [b[:h].hex(), b[h:].hex()]
    add('three-member-halves', halves, [0, 1, 2], drop=(1, 4))
    add('three-member-halves-spread', halves, [0, 2, 3, 5], drop=(1, 4))
    add('single-empty-source', ['', ''], [0, 1], drop=(0,))
    add('mixed-lengths', ['', '00', 'ff' * 31, '01020304050607', 'aa' * 300], [0, 1, 2, 4], drop=(0, 2, 3))
    add('single-member-halves', ['0a' * 11, '0b' * 9], [0, 1], drop=(0, 1))
    return cases

def main():
    check_non_mixed_golden()
    data = {
        'schema': 1,
        'description': 'Stream FEC vectors: GF(256) 0x11D, splitmix64 mixed coefficients, repairSeed(0, r). Derived independently; non-mixed layout validated against fec-upstream-kat.json.',
        'cases': dump_cases(),
    }
    OUT.write_text(json.dumps(data, indent=1) + '\n', encoding='utf-8')
    print('wrote', OUT, 'cases', len(data['cases']))

if __name__ == '__main__':
    main()