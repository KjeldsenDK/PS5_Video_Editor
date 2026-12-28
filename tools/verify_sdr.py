"""Checks an SDR export against the lossless export of the same edit.

    encodetest export sdr.mp4 lossless=edit.webm <recording>:<start>-<end> ...
    python verify_sdr.py sdr.mp4 edit.webm

Every frame of the MP4 is decoded and compared with the frames of the lossless file around the same time, so a frame that is missing,
doubled or swapped shows up. The sound is compared sample by sample. Needs ffmpeg and numpy.
"""
import json
import subprocess
import sys

import numpy as np

W, H, RATE = 192, 108, 48000
LONG = 120   # seconds; longer videos are decoded on the graphics card and compared in smaller pictures
failures = 0


def check(ok, text):
    global failures
    failures += not ok
    print(("ok    " if ok else "WRONG ") + text)


def run(*args):
    p = subprocess.run(args, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    return p.stdout, p.stderr.decode(errors="replace").strip()


def probe(path, entries, *more):
    return json.loads(run("ffprobe", "-v", "error", "-of", "json", *more, "-show_entries", entries, path)[0])


def frames(path, on_card):
    """Small grey pictures of all frames, in 8-bit steps."""
    w, h = (W // 2, H // 2) if on_card else (W, H)
    decode = ["-hwaccel", "cuda", "-hwaccel_output_format", "cuda"] if on_card else ["-threads", "8"]
    small = f"scale={w}:{h}:flags=area"
    small = f"scale_cuda=960:540:format=p010le,hwdownload,format=p010le,{small}" if on_card else small
    out, err = run("ffmpeg", "-v", "error", *decode, "-i", path, "-map", "0:v:0", "-fps_mode", "passthrough", "-vf", small, "-pix_fmt", "gray16le", "-f", "rawvideo", "-")
    return np.frombuffer(out, "<u2").reshape(-1, w * h).astype(np.float32) / 257, err


def sound(path):
    out, err = run("ffmpeg", "-v", "error", "-i", path, "-map", "0:a:0", "-f", "f32le", "-ac", "2", "-ar", str(RATE), "-")
    return np.frombuffer(out, "<f4").reshape(-1, 2), err


def main(sdr, lossless):
    info = probe(sdr, "stream=codec_name,codec_type,profile,codec_tag_string,width,height,pix_fmt,color_range,color_space,color_transfer,color_primaries,r_frame_rate,avg_frame_rate,nb_frames,duration,start_time:format=duration,start_time")
    v = next(s for s in info["streams"] if s["codec_type"] == "video")
    a = next((s for s in info["streams"] if s["codec_type"] == "audio"), None)
    print(f"      {v['codec_name']} {v['profile']} {v['codec_tag_string']} {v['width']}x{v['height']} {v['pix_fmt']} {v['r_frame_rate']}")
    check([v.get(k) for k in ("color_range", "color_space", "color_transfer", "color_primaries")] == ["tv", "bt709", "bt709", "bt709"], "marked as ordinary SDR (BT.709, limited range)")
    check(v["r_frame_rate"] == v["avg_frame_rate"], "constant frame rate")
    num, den = map(int, v["r_frame_rate"].split("/"))
    fps = num / den

    packets = probe(sdr, "packet=pts,dts,flags,size", "-select_streams", "v:0")["packets"]
    pts, dts = np.array([p["pts"] for p in packets]), np.array([p["dts"] for p in packets])
    check((np.diff(dts) > 0).all() and (pts >= dts).all(), "decoding order is valid")
    check((np.diff(np.sort(pts)) == den).all(), "no frame time is missing or used twice")
    keys = np.array([i for i, p in enumerate(packets) if "K" in p["flags"]])
    check(keys[0] == 0 and np.diff(np.append(keys, len(packets))).max() <= round(2 * fps) + 1, "a keyframe at least every two seconds")

    on_card = float(info["format"]["duration"]) > LONG
    got, err = frames(sdr, on_card)
    check(not err, "video decodes without errors" + (": " + err[:300] if err else ""))
    check(len(got) == len(packets) == int(v["nb_frames"]), f"{len(got)} frames decoded")
    ref, _ = frames(lossless, on_card)
    ms = np.array(sorted(float(p["pts_time"]) for p in probe(lossless, "packet=pts_time", "-select_streams", "v:0")["packets"])) * 1000
    # For every output frame the recorded frame whose picture fits best, among those within 5 frames.
    at = np.arange(len(got)) * 1000 / fps
    after = np.clip(np.searchsorted(ms, at), 1, len(ms) - 1)
    nominal = np.where(at - ms[after - 1] <= ms[after] - at, after - 1, after)
    near = np.clip(nominal[:, None] + np.arange(-5, 6), 0, len(ref) - 1)
    diff = np.empty((len(got), 11), np.float32)

    def compare(i, j, learn_from, learn_to, step):
        """Fills diff for the frames i to j. The brightness curve between the two files (the middle SDR value for every HDR value) is learned nearby."""
        bins = np.digitize(ref[near[learn_from:learn_to:step, 5]].ravel(), np.arange(1, 256))
        order = np.argsort(bins, kind="stable")
        groups = np.split(got[learn_from:learn_to:step].ravel()[order], np.searchsorted(bins[order], np.arange(1, 256)))
        known = [k for k, g in enumerate(groups) if len(g) > 20]
        middle = [np.median(groups[k]) for k in known]
        for k in range(11):
            diff[i:j, k] = np.abs(got[i:j] - np.interp(ref[near[i:j, k]], np.array(known) + 0.5, middle)).mean(1)

    def misplaced():
        # Where little moves, neighbouring frames look alike (and many games draw every picture twice): count only what fits clearly better elsewhere.
        best = near[np.arange(len(got)), diff.argmin(1)]
        return (diff[:, 5] > 1.3 * diff.min(1) + 0.1) & (np.abs(ms[best] - at) > 0.5)

    for i in range(0, len(got), 600):
        compare(i, i + 600, i, i + 600, 3)
    for i in np.where(misplaced())[0]:
        compare(i, i + 1, max(0, i - 8), i + 9, 1)   # a flash or a fade has a curve of its own
    wrong = misplaced()
    moving = (np.abs(diff[:, 4] - diff[:, 5]) > 0.1) | (np.abs(diff[:, 6] - diff[:, 5]) > 0.1)
    check(not wrong.any(), f"every frame is in its place ({wrong.sum()} are not{': ' + str(np.where(wrong)[0][:10]) if wrong.any() else ''}); "
                           f"{moving.sum()} of {len(got)} differ visibly from a neighbour; difference to the source {np.median(diff[:, 5]):.2f}, at most {diff[:, 5].max():.2f} of 255")

    if a:
        x, err = sound(sdr)
        y, _ = sound(lossless)
        check(not err, "sound decodes without errors" + (": " + err[:300] if err else ""))
        # The recorded sound can only be cut every 20 ms, and AAC comes in blocks of 1024 samples, which ffmpeg always decodes in full.
        check(-150 <= len(x) - len(y) <= 1024 + 150 and abs(len(x) / RATE - len(got) / fps) < 0.04,
              f"length: picture {len(got) / fps:.3f} s, sound {len(x) / RATE:.3f} s, recorded sound {len(y) / RATE:.3f} s")
        for name, start in [("start", 0), ("end", max(0, min(len(x), len(y)) - 12 * RATE))]:
            p, q = x[start:start + 10 * RATE].mean(1), y[start:start + 10 * RATE].mean(1)
            n = 1 << 20
            c = np.fft.irfft(np.fft.rfft(p, n) * np.conj(np.fft.rfft(q, n)), n)
            shift = int(np.argmax(c)); shift -= n if shift > n // 2 else 0
            m = min(len(p), len(q)) - abs(shift) - 1
            e = p[max(shift, 0):][:m] - q[max(-shift, 0):][:m]
            # The lossless file's Opus start-up delay is removed by some ffmpeg versions and not by others: 120 samples = 2.5 ms.
            check(abs(shift) <= 480, f"sound at the {name}: {shift} samples ({shift / 48:.1f} ms) from the lossless file, difference {20 * np.log10(e.std() / (q.std() + 1e-9) + 1e-9):.0f} dB")
    print("ALL OK" if failures == 0 else f"{failures} WRONG")
    return failures


if __name__ == "__main__":
    sys.exit(min(main(sys.argv[1], sys.argv[2]), 1))
