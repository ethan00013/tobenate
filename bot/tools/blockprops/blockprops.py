"""blocks.json report -> compact block state property table for the bot.

output: {"version": ..., "blocks": {name: [firstStateId, [[prop, [values...]], ...]]}} (only blocks with properties).
a state's properties come from (id - first) in mixed radix, the last property varying fastest; this script checks that
against every state in the report before writing.
"""
import json
import sys

report, out = sys.argv[1], sys.argv[2]
d = json.load(open(report))
blocks = {}
checked = 0
for name, b in d.items():
    props = b.get('properties')
    if not props:
        continue
    names = sorted(props.keys())
    first = min(s['id'] for s in b['states'])
    for s in b['states']:
        i = s['id'] - first
        decoded = {}
        for p in reversed(names):
            vals = props[p]
            decoded[p] = vals[i % len(vals)]
            i //= len(vals)
        assert decoded == s['properties'], (name, s, decoded)
        checked += 1
    blocks[name.removeprefix('minecraft:')] = [first, [[p, props[p]] for p in names]]
json.dump({'blocks': blocks}, open(out, 'w'), separators=(',', ':'))
print(f'{len(blocks)} blocks, {checked} states checked')
