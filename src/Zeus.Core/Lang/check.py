"""Checks the language files against tr.txt: every number present, the same {n} holes, the same colour codes.
Usage: python check.py [code ...]   (no code: every file)"""
import re, sys, os, collections
here = os.path.dirname(os.path.abspath(__file__))

def read(code):
    lines = {}
    for line in open(os.path.join(here, code + '.txt'), encoding='utf-8'):
        line = line.rstrip('\n')
        n, _, text = line.partition('|')
        if n.isdigit(): lines[int(n)] = text
    return lines

src = read('tr')
codes = sys.argv[1:] or [f[:-4] for f in os.listdir(here) if f.endswith('.txt') and f != 'tr.txt']
bad = 0
for code in sorted(codes):
    tr = read(code)
    problems = []
    for n, text in src.items():
        if n not in tr: problems.append(f'{n}: missing'); continue
        if sorted(re.findall(r'\{\d+\}', text)) != sorted(re.findall(r'\{\d+\}', tr[n])): problems.append(f'{n}: holes {re.findall(r"{[0-9]+}", tr[n])}')
        if collections.Counter(re.findall(r'`.', text)) != collections.Counter(re.findall(r'`.', tr[n])): problems.append(f'{n}: colours {"".join(re.findall(r"`.", tr[n]))} vs {"".join(re.findall(r"`.", text))}')
    print(f'{code}: {len(tr)} lines, {len(problems)} problems')
    for p in problems[:20]: print('   ', p)
    bad += len(problems)
sys.exit(1 if bad else 0)
