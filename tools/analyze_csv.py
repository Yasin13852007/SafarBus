import csv, sys

path = sys.argv[1]
rows = []
with open(path, newline="") as f:
    for row in csv.DictReader(f):
        rows.append({k: float(v) for k, v in row.items()})
if not rows:
    print("CSV is empty")
    sys.exit()

WIN = 5000  # ms per window
t0 = rows[0]["t_ms"]
buckets = {}
for r in rows:
    buckets.setdefault(int((r["t_ms"] - t0) // WIN), []).append(r)

def mm(g, k):
    v = [x[k] for x in g]
    return min(v), max(v)

print("t_s | n | speed_avg_kmh | lin_x min..max | lin_z min..max | ang_y min..max")
for b in sorted(buckets):
    g = buckets[b]
    sp = 3.6 * sum(x["speed_mps"] for x in g) / len(g)
    x0, x1 = mm(g, "lin_x")
    z0, z1 = mm(g, "lin_z")
    a0, a1 = mm(g, "ang_y")
    print(f"{b*5:3d} | {len(g):2d} | {sp:7.1f} | {x0:6.2f}..{x1:6.2f} | {z0:6.2f}..{z1:6.2f} | {a0:5.2f}..{a1:5.2f}")
