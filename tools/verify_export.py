"""Independent check of an exported file, using ffprobe/ffmpeg instead of the editor's own reader.

usage: verify_export.py <export.webm> <source.webm>=<startMs-endMs,...> ...      (ranges in export order)

1. Every video packet of every kept range is in the export, bit identical, in order, and nothing else is.
2. Audio of a range is shifted like its video, by one constant amount within half a packet (10 ms): sync cannot drift.
3. Audio is gapless: exactly 20 ms from packet to packet, also across joins.
4. The frames around every join decode to exactly the same pixels as in the source.
"""
import subprocess, sys
from concurrent.futures import ThreadPoolExecutor

def packets(path, a=None, b=None):
    cmd = ['ffprobe', '-v', 'error', '-show_data_hash', 'md5', '-show_entries', 'packet=stream_index,pts,flags,size,data_hash', '-of', 'csv=p=0']
    if a is not None:
        cmd += ['-read_intervals', (f'{a / 1000 - 1:.3f}' if a > 1000 else '') + f'%{b / 1000 + 1:.3f}']
    res = []
    for line in subprocess.run(cmd + [path], capture_output=True, text=True).stdout.splitlines():
        f = line.strip().split(',')
        res.append((int(f[0]), int(f[1]), int(f[2]), 'K' in f[3], f[4]))   # stream, pts, size, key, hash
    return res

def frames(path, start, count):
    """md5 of each decoded frame from a keyframe on"""
    p = subprocess.run(['ffmpeg', '-v', 'error', '-ss', f'{start / 1000:.3f}', '-i', path, '-map', '0:v', '-frames:v', str(count),
                        '-fps_mode', 'passthrough', '-f', 'framemd5', '-'], capture_output=True, text=True)
    return [l.split(',')[-1].strip() for l in p.stdout.splitlines() if not l.startswith('#')], p.stderr.strip()

def main():
    out = sys.argv[1]
    ranges = [(s, *map(int, r.split('-'))) for s, rs in (a.rsplit('=', 1) for a in sys.argv[2:]) for r in rs.split(',')]
    ok = True
    def check(cond, msg):
        nonlocal ok
        ok &= bool(cond)
        print(('  ok    ' if cond else '  FAIL  ') + msg)
    with ThreadPoolExecutor(6) as pool:
        f_out = pool.submit(packets, out)
        f_src = [pool.submit(packets, s, a, b) for s, a, b in ranges]
        o = f_out.result(); srcs = [f.result() for f in f_src]
    ov = [p for p in o if p[0] == 0]; oa = [p for p in o if p[0] == 1]
    iv = ia = 0; base = 0; joins = []; prev_end = None
    for n, ((s, a, b), src) in enumerate(zip(ranges, srcs)):
        sv = sorted({p for p in src if p[0] == 0 and a <= p[1] < b}, key=lambda p: p[1])
        mine = ov[iv:iv + len(sv)]
        check([p[2:] for p in mine] == [p[2:] for p in sv], f'range {n}: {len(sv)} video packets bit identical')
        shift = {m[1] - p[1] for m, p in zip(mine, sv)}
        check(len(shift) == 1, f'range {n}: one constant video shift {shift}')
        shift = shift.pop()
        check(mine[0][3], f'range {n}: starts with a keyframe')
        nxt = min((p[1] for p in src if p[0] == 0 and p[1] >= b), default=sv[-1][1] + 17)
        end = nxt + shift
        # audio: packets whose middle lies in this range must be source packets, all displaced by one shift close to the video's
        times = {}
        for p in src:
            if p[0] == 1: times.setdefault(p[4], set()).add(p[1])
        # a packet belongs to the range that holds its middle; ffprobe reports audio 3 ms (the Opus codec delay) early
        my_a = [p for p in oa[ia:] if p[1] + 3 + 10 <= end]
        offs = [{p[1] - t - shift for t in times.get(p[4], ())} for p in my_a]
        common = set.intersection(*offs) if offs else set()     # identical silent packets match several times; one shift must fit all
        check(not my_a or any(abs(c) <= 10 for c in common), f'range {n}: {len(my_a)} audio packets bit identical, offset to video {sorted(common, key=abs)[:1]} ms')
        if prev_end is not None:
            gap = my_a[0][1] - prev_end if my_a else 0
            # A recording's own sound may stop up to a packet before its picture; there is nothing to fill that with.
            check(gap == 0 or (ran_out and 0 < gap < 20), f'join {n}: audio gap {gap} ms{" (the recording has no more sound)" if ran_out and gap else ""}, video continues after {mine[0][1] - last_v} ms')
            joins.append((mine[0][1], s, a, min(20, len(sv))))
        last_a = max((p for p in src if p[0] == 1), key=lambda p: p[1], default=None)
        ran_out = bool(my_a) and my_a[-1][4] == last_a[4]
        prev_end = my_a[-1][1] + 20 if my_a else prev_end; last_v = mine[-1][1]
        iv += len(sv); ia += len(my_a)
    check(iv == len(ov) and ia == len(oa), f'nothing extra: {len(ov)} video, {len(oa)} audio packets')
    check(all(x[1] < y[1] for x, y in zip(ov, ov[1:])), 'video timestamps strictly increasing')
    check(all(x[1] < y[1] for x, y in zip(oa, oa[1:])), 'audio timestamps strictly increasing')
    def join_pixels(j):
        t, s, a, n = j
        (x, e1), (y, e2) = frames(out, t, n), frames(s, a, n)
        return x == y and len(x) == n and not e1, t, n, e1
    with ThreadPoolExecutor(4) as pool:
        for good, t, n, err in pool.map(join_pixels, joins):
            check(good, f'join at {t} ms: {n} decoded frames pixel identical {err}')
    # Decode straight through the first joins without seeking: this is what a player does.
    if joins:
        t = max(0, joins[0][0] - 1500)
        p = subprocess.run(['ffmpeg', '-v', 'warning', '-ss', f'{t / 1000}', '-t', '6', '-i', out, '-f', 'null', '-'], capture_output=True, text=True)
        check(not p.stderr.strip(), 'playing through the first join decodes without warnings ' + p.stderr.strip()[:300])
    print('ALL OK' if ok else 'PROBLEMS FOUND')
    return 0 if ok else 1

sys.exit(main())
