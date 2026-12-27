import math
import os
import random
import struct
import wave

RATE = 44100
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "companion", "sounds")
RNG = random.Random(7)


def bell(freq, dur, vol=0.6, decay=4.5):
    n = int(RATE * dur)
    parts = [(1.0, 1.0), (2.0, 0.35), (3.01, 0.18), (4.2, 0.08)]
    out = []
    for i in range(n):
        t = i / RATE
        env = math.exp(-decay * t) * min(1.0, t / 0.005)
        s = sum(a * math.sin(2 * math.pi * freq * m * t) for m, a in parts)
        out.append(vol * env * s / 1.6)
    return out


def buzz(freq, dur, vol=0.5):
    n = int(RATE * dur)
    out = []
    for i in range(n):
        t = i / RATE
        env = min(1.0, i / (0.01 * RATE), (n - i) / (0.03 * RATE))
        s = math.sin(2 * math.pi * freq * t) + 0.4 * math.sin(2 * math.pi * freq * 3 * t)
        out.append(vol * env * s / 1.4)
    return out


def hiss(dur, vol=0.5):
    n = int(RATE * dur)
    out = []
    prev = 0.0
    for i in range(n):
        x = RNG.uniform(-1, 1)
        y = x - 0.6 * prev
        prev = x
        env = min(1.0, i / (0.03 * RATE), (n - i) / (0.25 * RATE))
        out.append(vol * env * y / 1.6)
    return out


def murmur(dur, vol=0.12):
    n = int(RATE * dur)
    out = []
    lp = 0.0
    lp2 = 0.0
    for i in range(n):
        x = RNG.uniform(-1, 1)
        lp += 0.03 * (x - lp)
        lp2 += 0.03 * (lp - lp2)
        t = i / RATE
        mod = 0.6 + 0.4 * math.sin(2 * math.pi * 0.7 * t) * math.sin(2 * math.pi * 0.23 * t + 1.0)
        env = min(1.0, i / (0.4 * RATE), (n - i) / (0.4 * RATE))
        out.append(vol * env * mod * lp2 * 8.0)
    return out


def step(vol=0.4):
    n = int(RATE * 0.14)
    out = []
    lp = 0.0
    f = RNG.uniform(70, 110)
    for i in range(n):
        t = i / RATE
        x = RNG.uniform(-1, 1)
        lp += 0.25 * (x - lp)
        env = math.exp(-t * 38.0)
        out.append(vol * env * (0.6 * math.sin(2 * math.pi * f * t) + 0.8 * lp))
    return out


def render(items):
    total = max(int(RATE * st) + len(s) for st, s in items)
    buf = [0.0] * total
    for st, s in items:
        o = int(RATE * st)
        for i, v in enumerate(s):
            buf[o + i] += v
    return buf


def save(name, buf, peak_target=0.6):
    os.makedirs(OUT, exist_ok=True)
    peak = max(1e-9, max(abs(v) for v in buf))
    scale = peak_target / peak
    path = os.path.join(OUT, name + ".wav")
    with wave.open(path, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes(b"".join(struct.pack("<h", int(max(-1.0, min(1.0, v * scale)) * 32767)) for v in buf))
    print("wrote", path)


save("enter", render([(0.0, buzz(660, 0.12, 0.35))]))
save("approach", render([(0.0, bell(1175, 0.7)), (0.4, bell(1175, 0.9))]))
save("served", render([(0.0, bell(784, 0.9)), (0.3, bell(1047, 1.2))]))
save("missed", render([(0.0, buzz(180, 0.2)), (0.28, buzz(180, 0.3))]))
save("finished", render([(0.0, bell(523, 0.9)), (0.25, bell(659, 0.9)), (0.5, bell(784, 0.9)), (0.8, bell(1047, 1.6))]))

# boarding: door hiss, murmur, footsteps, door closing (about 6 seconds)
items = [(0.0, hiss(0.55, 0.45)), (0.4, murmur(4.9))]
t = 0.7
while t < 5.2:
    items.append((t, step(RNG.uniform(0.25, 0.45))))
    t += RNG.uniform(0.28, 0.55)
items.append((5.35, hiss(0.65, 0.4)))
save("boarding", render(items), 0.45)
