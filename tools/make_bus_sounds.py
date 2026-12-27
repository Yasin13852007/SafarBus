import math
import os
import random
import struct
import wave

RATE = 22050
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "companion", "sounds")
RNG = random.Random(11)
VOWELS = [(730, 1090, 2440), (530, 1840, 2480), (270, 2290, 3010), (570, 840, 2410), (300, 870, 2240)]


def resonate(x, freq, bw):
    r = math.exp(-math.pi * bw / RATE)
    c1 = 2.0 * r * math.cos(2.0 * math.pi * freq / RATE)
    c2 = -r * r
    gain = 1.0 - r
    y1 = 0.0
    y2 = 0.0
    out = []
    for v in x:
        y = gain * v + c1 * y1 + c2 * y2
        y2 = y1
        y1 = y
        out.append(y)
    return out


def voice(dur, f0):
    n = int(RATE * dur)
    src = []
    ph = 0.0
    for i in range(n):
        t = i / RATE
        f = f0 * (1.0 + 0.02 * math.sin(2 * math.pi * 5.5 * t) + 0.05 * math.sin(2 * math.pi * 0.4 * t))
        ph = (ph + f / RATE) % 1.0
        src.append(2.0 * ph - 1.0)
    out = [0.0] * n
    t = RNG.uniform(0.0, 0.3)
    while t < dur - 0.1:
        sl = RNG.uniform(0.12, 0.28)
        gap = RNG.uniform(0.02, 0.25) if RNG.random() < 0.7 else RNG.uniform(0.4, 0.9)
        a = int(t * RATE)
        b = min(n, int((t + sl) * RATE))
        seg = src[a:b]
        f1, f2, f3 = RNG.choice(VOWELS)
        y1 = resonate(seg, f1, 90)
        y2 = resonate(seg, f2, 110)
        y3 = resonate(seg, f3, 160)
        m = len(seg)
        for j in range(m):
            env = max(0.0, math.sin(math.pi * j / max(1, m - 1))) ** 1.5
            out[a + j] = (y1[j] + 0.6 * y2[j] + 0.3 * y3[j]) * env
        t += sl + gap
    return out


def norm(buf, target):
    peak = max(1e-9, max(abs(v) for v in buf))
    return [v * target / peak for v in buf]


def babble(dur):
    n = int(RATE * dur)
    buf = [0.0] * n
    for f0 in (98, 118, 135, 160, 190, 215):
        v = voice(dur, f0)
        amp = RNG.uniform(0.7, 1.0)
        for i in range(n):
            buf[i] += amp * v[i]
    return norm(buf, 0.25)


def step(vol):
    n = int(RATE * 0.34)
    out = [0.0] * n
    f = RNG.uniform(85, 130)
    lp = 0.0
    for i in range(n):
        t = i / RATE
        x = RNG.uniform(-1.0, 1.0)
        lp += 0.35 * (x - lp)
        hp = x - lp
        v = 0.0
        if t < 0.06:
            v += 0.25 * lp * (t / 0.06)
        th = t - 0.06
        if th >= 0:
            v += 0.9 * math.sin(2 * math.pi * f * (1 + 0.8 * math.exp(-th * 60)) * th) * math.exp(-th * 30)
            v += 0.5 * hp * math.exp(-th * 90)
        tt = t - 0.16
        if tt >= 0:
            v += 0.4 * math.sin(2 * math.pi * f * 1.4 * tt) * math.exp(-tt * 45)
            v += 0.25 * hp * math.exp(-tt * 110)
        out[i] = vol * v
    return out


def steps_track(dur):
    items = []
    for period, jitter, vol0 in ((0.52, 0.05, 0.55), (0.64, 0.07, 0.4), (0.78, 0.09, 0.3)):
        t = RNG.uniform(0.0, period)
        while t < dur - 0.4:
            items.append((t, step(vol0 * RNG.uniform(0.7, 1.0))))
            t += period + RNG.uniform(-jitter, jitter)
    return items


def rustle(dur, vol=0.2):
    n = int(RATE * dur)
    out = []
    lp = 0.0
    for i in range(n):
        x = RNG.uniform(-1.0, 1.0)
        lp += 0.5 * (x - lp)
        hp = x - lp
        t = i / RATE
        env = (1 - math.cos(2 * math.pi * min(1.0, i / n))) / 2 * (0.6 + 0.4 * math.sin(2 * math.pi * 23 * t))
        out.append(vol * env * hp)
    return out


def clunk(vol=0.8):
    n = int(RATE * 0.18)
    out = []
    for i in range(n):
        t = i / RATE
        out.append(vol * (math.sin(2 * math.pi * 70 * t * (1 + 0.5 * math.exp(-t * 40))) * math.exp(-t * 22)
                          + 0.3 * RNG.uniform(-1, 1) * math.exp(-t * 120)))
    return out


def air(dur, vol):
    n = int(RATE * dur)
    out = []
    lp = 0.0
    for i in range(n):
        x = RNG.uniform(-1.0, 1.0)
        lp += 0.6 * (x - lp)
        hp = x - lp
        t = i / RATE
        env = min(1.0, i / (0.02 * RATE)) * math.exp(-3.0 * t / dur)
        out.append(vol * env * (hp + 0.3 * lp))
    return out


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


def render(items):
    total = max(int(RATE * st) + len(s) for st, s in items)
    buf = [0.0] * total
    for st, s in items:
        o = int(RATE * st)
        for i, v in enumerate(s):
            buf[o + i] += v
    return buf


def fade(buf, n=220):
    m = len(buf)
    for i in range(min(n, m // 2)):
        k = i / n
        buf[i] *= k
        buf[m - 1 - i] *= k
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


save("door_open", render([(0.0, clunk(0.6)), (0.05, air(0.7, 0.55))]), 0.6)
save("closing", render([(0.0, air(0.45, 0.5)), (0.4, clunk(0.7)), (0.85, bell(784, 0.9)), (1.15, bell(1047, 1.2))]), 0.6)
save("closing_bad", render([(0.0, air(0.45, 0.5)), (0.4, clunk(0.7)), (0.85, buzz(180, 0.2)), (1.13, buzz(180, 0.3))]), 0.6)
items = [(0.0, babble(4.0))] + steps_track(4.0) + [(0.7, rustle(0.5)), (2.0, rustle(0.4)), (3.1, rustle(0.45))]
save("steps", fade(render(items)), 0.5)
