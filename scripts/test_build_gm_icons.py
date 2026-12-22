#!/usr/bin/env python3
"""Unit tests for build_gm_icons.py (synthetic V2/V4/V5, overlay precedence, collisions, cache)."""

from __future__ import annotations

import hashlib
import io
import json
import struct
import tempfile
import unittest
import zlib
from pathlib import Path
from unittest import mock

import numpy as np
from PIL import Image

if __package__:
    from . import build_gm_icons as mod
else:
    import build_gm_icons as mod


# ---------------------------------------------------------------------------
# Synthetic NPK / IMG builders for self-contained unit tests
# ---------------------------------------------------------------------------

def _xor_npk_name(name: str) -> bytes:
    raw = name.encode("utf-8")[:255]
    padded = raw + b"\x00" * (256 - len(raw))
    return bytes(a ^ b for a, b in zip(padded, mod.NPK_XOR_KEY))


def make_npk(entries: list[tuple[str, bytes]]) -> bytes:
    header_size = 16 + 4 + len(entries) * 264
    out = bytearray()
    out += mod.NPK_MAGIC
    out += struct.pack("<I", len(entries))
    off = header_size
    for name, payload in entries:
        out += struct.pack("<II", off, len(payload))
        out += _xor_npk_name(name)
        off += len(payload)
    for _name, payload in entries:
        out += payload
    return bytes(out)


def _encode_argb1555(rgba: np.ndarray) -> bytes:
    r = (rgba[..., 0].astype(np.uint16) >> 3) & 0x1F
    g = (rgba[..., 1].astype(np.uint16) >> 3) & 0x1F
    b = (rgba[..., 2].astype(np.uint16) >> 3) & 0x1F
    a = np.where(rgba[..., 3] >= 128, 1, 0).astype(np.uint16)
    px = (a << 15) | (r << 10) | (g << 5) | b
    return px.astype("<u2").tobytes()


def _encode_argb4444(rgba: np.ndarray) -> bytes:
    a = (rgba[..., 3].astype(np.uint16) >> 4) & 0x0F
    r = (rgba[..., 0].astype(np.uint16) >> 4) & 0x0F
    g = (rgba[..., 1].astype(np.uint16) >> 4) & 0x0F
    b = (rgba[..., 2].astype(np.uint16) >> 4) & 0x0F
    px = (a << 12) | (r << 8) | (g << 4) | b
    return px.astype("<u2").tobytes()


def _encode_argb8888(rgba: np.ndarray) -> bytes:
    bgra = np.empty_like(rgba)
    bgra[..., 0] = rgba[..., 2]
    bgra[..., 1] = rgba[..., 1]
    bgra[..., 2] = rgba[..., 0]
    bgra[..., 3] = rgba[..., 3]
    return bgra.tobytes()


def make_img_v2(frames: list[dict]) -> bytes:
    """Build a synthetic IMG V2 binary.

    Each frame dict:
      - {"link": target_idx}
      - {"fmt": FMT_ARGB*, "comp": COMP_NONE|COMP_ZLIB, "rgba": np.ndarray, "x":0, "y":0, "cw":28, "ch":28}
    """
    idx_buf = bytearray()
    data_buf = bytearray()
    for f in frames:
        if "link" in f:
            idx_buf += struct.pack("<Ii", mod.FMT_LINK, f["link"])
            continue
        rgba = f["rgba"]
        h, w = rgba.shape[:2]
        fmt = f["fmt"]
        comp = f.get("comp", mod.COMP_ZLIB)
        if fmt == mod.FMT_ARGB1555:
            raw = _encode_argb1555(rgba)
        elif fmt == mod.FMT_ARGB4444:
            raw = _encode_argb4444(rgba)
        elif fmt == mod.FMT_ARGB8888:
            raw = _encode_argb8888(rgba)
        else:
            raise ValueError(fmt)
        payload = zlib.compress(raw) if comp == mod.COMP_ZLIB else raw
        idx_buf += struct.pack(
            "<IIIIIiiII",
            fmt, comp, w, h, len(payload),
            f.get("x", 0), f.get("y", 0), f.get("cw", 28), f.get("ch", 28),
        )
        data_buf += payload
    hdr = mod.IMG_MAGIC + struct.pack("<IIII", len(idx_buf), 0, 2, len(frames))
    return hdr + bytes(idx_buf) + bytes(data_buf)


def make_img_v4(palette_rgba: list[tuple[int, int, int, int]], frames_idx: list[np.ndarray]) -> bytes:
    pal_bytes = b"".join(struct.pack("<4B", *c) for c in palette_rgba)
    idx_buf = bytearray()
    data_buf = bytearray()
    for grid in frames_idx:
        h, w = grid.shape
        payload = zlib.compress(grid.astype(np.uint8).tobytes())
        idx_buf += struct.pack("<IIIIIiiII", mod.FMT_ARGB1555, mod.COMP_ZLIB, w, h, len(payload), 0, 0, 28, 28)
        data_buf += payload
    hdr = mod.IMG_MAGIC + struct.pack("<IIIII", len(idx_buf), 0, 4, len(frames_idx), len(palette_rgba))
    return hdr + pal_bytes + bytes(idx_buf) + bytes(data_buf)


def _make_solid_dxt5_dds(w: int, h: int, r5: int, g6: int, b5: int, alpha: int) -> bytes:
    """Create a 128-byte DDS header + solid-color DXT5 (BC3) block payload."""
    bw = (w + 3) // 4
    bh = (h + 3) // 4
    c0 = (r5 << 11) | (g6 << 5) | b5
    # alpha0=alpha, alpha1=alpha, all 16 3-bit indices=0 -> solid alpha
    # color0=c0, color1=c0, all 16 2-bit indices=0 -> solid color
    block = struct.pack("<BB6BHH4B", alpha, alpha, 0, 0, 0, 0, 0, 0, c0, c0, 0, 0, 0, 0)
    dds_hdr = b"DDS " + b"\x00" * 124
    return dds_hdr + block * (bw * bh)


def _make_solid_dxt1_dds(w: int, h: int, r5: int, g6: int, b5: int) -> bytes:
    bw = (w + 3) // 4
    bh = (h + 3) // 4
    c0 = (r5 << 11) | (g6 << 5) | b5
    # c0 > c1 (c1=0) -> opaque DXT1 block, index 0 selects c0
    block = struct.pack("<HH4B", c0, 0, 0, 0, 0, 0)
    dds_hdr = b"DDS " + b"\x00" * 124
    return dds_hdr + block * (bw * bh)


def _make_solid_dxt3_dds(w: int, h: int, r5: int, g6: int, b5: int, alpha4: int) -> bytes:
    bw = (w + 3) // 4
    bh = (h + 3) // 4
    ab = (alpha4 & 0x0F) | ((alpha4 & 0x0F) << 4)
    c0 = (r5 << 11) | (g6 << 5) | b5
    block = bytes([ab] * 8) + struct.pack("<HH4B", c0, 0, 0, 0, 0, 0)
    dds_hdr = b"DDS " + b"\x00" * 124
    return dds_hdr + block * (bw * bh)


def make_img_v5_mixed() -> tuple[bytes, dict[str, tuple[int, int, int, int]]]:
    """Build a synthetic IMG V5 with:
      - dds[0]: DXT5 (0x14) solid crimson (255, 0, 0, 200)
      - dds[1]: DXT1 (0x12) solid green (0, 255, 0, 255)
      - dds[2]: DXT3 (0x13) solid blue (0, 0, 255, 170)
      - dds[3]: raw ARGB8888 (0x10) 56x28 atlas with a 28x28 tile + rotated marker
      - frame[0]: dds[0] DXT5 (28x28)
      - frame[1]: dds[1] DXT1 (28x28)
      - frame[2]: dds[2] DXT3 (28x28)
      - frame[3]: dds[3] ARGB8888 rotated=1 tile (top-left pixel tests 90-deg CCW restoration)
      - frame[4]: inline COMP_ZLIB ARGB8888 yellow (255, 255, 0, 255)
      - frame[5]: LINK -> frame[0]
    """
    dds0_raw = _make_solid_dxt5_dds(32, 32, 31, 0, 0, 200)
    dds1_raw = _make_solid_dxt1_dds(32, 32, 0, 63, 0)
    dds2_raw = _make_solid_dxt3_dds(32, 32, 0, 0, 31, 10)  # 10 * 17 = 170

    # Create a 28x28 tile rotated 90 deg CW: put a distinctive cyan pixel at (row=0, col=27)
    # so after rot90(k=1) (90 deg CCW), it lands at (row=0, col=0)!
    atlas3 = np.zeros((28, 28, 4), dtype=np.uint8)
    atlas3[:, :] = (10, 20, 30, 255)
    atlas3[0, 27] = (0, 255, 255, 255)
    dds3_raw = _encode_argb8888(atlas3)

    dds_defs = [
        (mod.FMT_DXT5, 0, dds0_raw, 32, 32),
        (mod.FMT_DXT1, 1, dds1_raw, 32, 32),
        (mod.FMT_DXT3, 2, dds2_raw, 32, 32),
        (mod.FMT_ARGB8888, 3, dds3_raw, 28, 28),
    ]
    dds_hdrs = bytearray()
    dds_payloads = bytearray()
    for fmt, idx, raw, w, h in dds_defs:
        comp = zlib.compress(raw)
        dds_hdrs += struct.pack("<7I", 1, fmt, idx, len(comp), len(raw), w, h)
        dds_payloads += comp

    yellow = np.zeros((28, 28, 4), dtype=np.uint8)
    yellow[:, :] = (255, 255, 0, 255)
    inline_comp = zlib.compress(_encode_argb8888(yellow))

    frame_hdrs = bytearray()
    # frame 0: DXT5
    frame_hdrs += struct.pack("<IIIIIiiII7I", mod.FMT_DXT5, mod.COMP_DDS, 28, 28, 0, 0, 0, 28, 28, 0, 0, 0, 0, 28, 28, 0)
    # frame 1: DXT1
    frame_hdrs += struct.pack("<IIIIIiiII7I", mod.FMT_DXT1, mod.COMP_DDS, 28, 28, 0, 0, 0, 28, 28, 0, 1, 0, 0, 28, 28, 0)
    # frame 2: DXT3
    frame_hdrs += struct.pack("<IIIIIiiII7I", mod.FMT_DXT3, mod.COMP_DDS, 28, 28, 0, 0, 0, 28, 28, 0, 2, 0, 0, 28, 28, 0)
    # frame 3: ARGB8888 atlas rotated=1
    frame_hdrs += struct.pack("<IIIIIiiII7I", mod.FMT_ARGB8888, mod.COMP_DDS, 28, 28, 0, 0, 0, 28, 28, 0, 3, 0, 0, 28, 28, 1)
    # frame 4: inline ZLIB ARGB8888
    frame_hdrs += struct.pack("<IIIIIiiII", mod.FMT_ARGB8888, mod.COMP_ZLIB, 28, 28, len(inline_comp), 0, 0, 28, 28)
    # frame 5: LINK -> 0
    frame_hdrs += struct.pack("<Ii", mod.FMT_LINK, 0)

    total_len = 44 + len(dds_hdrs) + len(frame_hdrs) + len(dds_payloads) + len(inline_comp)
    hdr = mod.IMG_MAGIC + struct.pack("<IIIIIII", len(frame_hdrs), 0, 5, 6, len(dds_defs), total_len, 0)
    blob = hdr + bytes(dds_hdrs) + bytes(frame_hdrs) + bytes(dds_payloads) + inline_comp
    assert len(blob) == total_len
    expected = {
        "dxt5": (255, 0, 0, 200),
        "dxt1": (0, 255, 0, 255),
        "dxt3": (0, 0, 255, 170),
        "rot_tl": (0, 255, 255, 255),
        "inline": (255, 255, 0, 255),
    }
    return blob, expected


def _decode_webp_rgba(wb: bytes) -> np.ndarray:
    with Image.open(io.BytesIO(wb)) as im:
        return np.array(im.convert("RGBA"))


# ---------------------------------------------------------------------------
# Test cases
# ---------------------------------------------------------------------------

class TestGMIconBuilder(unittest.TestCase):

    def test_v2_v4_v5_decoding_dedup_and_overlay(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            ip2 = root / "ImagePacks2"
            ip2.mkdir()

            # 1. V2 IMG with ARGB1555, ARGB4444, ARGB8888, LINK, and centered 14x14 sprite
            f0 = np.zeros((28, 28, 4), dtype=np.uint8)
            f0[:, :] = (255, 0, 0, 255)  # ARGB1555 red
            f1 = np.zeros((28, 28, 4), dtype=np.uint8)
            f1[:, :] = (0, 255, 0, 136)  # ARGB4444 green semi-transparent (0x8*17=136)
            f2 = np.zeros((28, 28, 4), dtype=np.uint8)
            f2[:, :] = (12, 34, 56, 255)  # ARGB8888 exact RGB
            f4 = np.zeros((14, 14, 4), dtype=np.uint8)
            f4[:, :] = (200, 100, 50, 255)  # non-28x28 canvas -> centered at (7, 7)

            img_v2 = make_img_v2([
                {"fmt": mod.FMT_ARGB1555, "comp": mod.COMP_ZLIB, "rgba": f0},
                {"fmt": mod.FMT_ARGB4444, "comp": mod.COMP_NONE, "rgba": f1},
                {"fmt": mod.FMT_ARGB8888, "comp": mod.COMP_ZLIB, "rgba": f2},
                {"link": 2},  # exact duplicate of frame 2 -> deduplicated!
                {"fmt": mod.FMT_ARGB8888, "comp": mod.COMP_ZLIB, "rgba": f4, "cw": 14, "ch": 14},
            ])
            (ip2 / "sprite_item_v2.NPK").write_bytes(make_npk([("sprite/item/test/v2.img", img_v2)]))

            # 2. V4 IMG with palette
            pal = [(0, 0, 0, 0), (123, 45, 67, 255)]
            grid = np.ones((28, 28), dtype=np.uint8)
            img_v4 = make_img_v4(pal, [grid])
            (ip2 / "sprite_item_v4.NPK").write_bytes(make_npk([("sprite/item/test/v4.img", img_v4)]))

            # 3. V5 IMG mixed DXT1/3/5 + rotated ARGB8888 + inline + LINK
            img_v5, exp_v5 = make_img_v5_mixed()
            (ip2 / "sprite_item_v5.NPK").write_bytes(make_npk([("sprite/item/emblem/v5.img", img_v5)]))

            # Build base pack
            base_out = root / "gm-icons-base.bin"
            base_manifest = root / "base-manifest.json"
            cache_dir = root / "cache"
            rc = mod.main([
                "--mode", "base",
                "--image-packs", str(ip2),
                "--output", str(base_out),
                "--manifest", str(base_manifest),
                "--cache-dir", str(cache_dir),
                "--workers", "2",
            ])
            self.assertEqual(rc, 0)
            m_base = json.loads(base_manifest.read_text(encoding="utf-8"))
            # 5 (v2) + 1 (v4) + 6 (v5) = 12 frames; 2 LINKs dedup to 10 unique blobs
            self.assertEqual(m_base["pack"]["frameCount"], 12)
            self.assertEqual(m_base["pack"]["blobCount"], 10)
            self.assertEqual(m_base["pack"]["flags"], 0)
            self.assertEqual(m_base["decodeErrorCount"], 0)

            # Second run with incremental cache produces identical contentSHA256
            base_out2 = root / "gm-icons-base-cached.bin"
            rc2 = mod.main([
                "--mode", "base",
                "--image-packs", str(ip2),
                "--output", str(base_out2),
                "--cache-dir", str(cache_dir),
                "--workers", "2",
            ])
            self.assertEqual(rc2, 0)
            self.assertEqual(base_out.read_bytes(), base_out2.read_bytes())

            # Verify decoded pixels from base pack
            with mod.GMIconPackReader(base_out) as br:
                vr = br.verify_integrity(deep_decode_limit=20)
                self.assertEqual(vr["integrity"], "OK")
                self.assertEqual(vr["deepDecodedBlobs"], 10)

                # V2 checks
                self.assertEqual(tuple(_decode_webp_rgba(br.read_webp("item/test/v2.img", 0)[1])[0, 0]), (255, 0, 0, 255))
                self.assertEqual(tuple(_decode_webp_rgba(br.read_webp("item/test/v2.img", 1)[1])[0, 0]), (0, 255, 0, 136))
                h2, wb2 = br.read_webp("item/test/v2.img", 2)
                h3, wb3 = br.read_webp("item/test/v2.img", 3)
                self.assertEqual(h2, h3)  # LINK dedup
                self.assertEqual(tuple(_decode_webp_rgba(wb2)[0, 0]), (12, 34, 56, 255))
                arr4 = _decode_webp_rgba(br.read_webp("item/test/v2.img", 4)[1])
                self.assertEqual(tuple(arr4[0, 0]), (0, 0, 0, 0))
                self.assertEqual(tuple(arr4[7, 7]), (200, 100, 50, 255))

                # V4 check
                self.assertEqual(tuple(_decode_webp_rgba(br.read_webp("item/test/v4.img", 0)[1])[10, 10]), (123, 45, 67, 255))

                # V5 checks (DXT5, DXT1, DXT3, rotated ARGB8888, inline, LINK)
                self.assertEqual(tuple(_decode_webp_rgba(br.read_webp("item/emblem/v5.img", 0)[1])[5, 5]), exp_v5["dxt5"])
                self.assertEqual(tuple(_decode_webp_rgba(br.read_webp("item/emblem/v5.img", 1)[1])[5, 5]), exp_v5["dxt1"])
                self.assertEqual(tuple(_decode_webp_rgba(br.read_webp("item/emblem/v5.img", 2)[1])[5, 5]), exp_v5["dxt3"])
                self.assertEqual(tuple(_decode_webp_rgba(br.read_webp("item/emblem/v5.img", 3)[1])[0, 0]), exp_v5["rot_tl"])
                self.assertEqual(tuple(_decode_webp_rgba(br.read_webp("item/emblem/v5.img", 4)[1])[5, 5]), exp_v5["inline"])
                self.assertEqual(br.lookup_hash("item/emblem/v5.img", 0), br.lookup_hash("item/emblem/v5.img", 5))

            # 4. Build an incremental overlay NPK that overrides item/test/v2.img frame 0 AND adds new item/patch/new.img frame 0
            ov_f0 = np.zeros((28, 28, 4), dtype=np.uint8)
            ov_f0[:, :] = (9, 88, 177, 255)
            ov_new = np.zeros((28, 28, 4), dtype=np.uint8)
            ov_new[:, :] = (77, 66, 55, 255)
            ov_npk = root / "patch_custom.NPK"
            ov_npk.write_bytes(make_npk([
                ("sprite/item/test/v2.img", make_img_v2([{"fmt": mod.FMT_ARGB8888, "rgba": ov_f0}])),
                ("sprite/item/patch/new.img", make_img_v2([{"fmt": mod.FMT_ARGB8888, "rgba": ov_new}])),
            ]))

            ov_out = root / "gm-icons-overlay.bin"
            rc_ov = mod.main([
                "--mode", "overlay",
                "--npk", str(ov_npk),
                "--output", str(ov_out),
            ])
            self.assertEqual(rc_ov, 0)

            with mod.GMIconPackReader(base_out) as br, mod.GMIconPackReader(ov_out) as ordr:
                self.assertTrue(ordr.is_overlay)
                self.assertFalse(br.is_overlay)
                self.assertEqual(ordr.verify_integrity(deep_decode_limit=10)["integrity"], "OK")
                store = mod.LayeredIconStore(base=br, overlay=ordr)

                # Overridden frame resolves from overlay with new color
                layer0, _h0, wb0 = store.lookup("Item\\test\\v2.img", 0)
                self.assertEqual(layer0, "overlay")
                self.assertEqual(tuple(_decode_webp_rgba(wb0)[0, 0]), (9, 88, 177, 255))

                # Unmodified sibling frame still falls back to base
                layer2, _h2, wb2 = store.lookup("item/test/v2.img", 2)
                self.assertEqual(layer2, "base")
                self.assertEqual(tuple(_decode_webp_rgba(wb2)[0, 0]), (12, 34, 56, 255))

                # Brand-new frame resolves from overlay
                layer_n, _hn, wbn = store.lookup("sprite/item/patch/new.img", 0)
                self.assertEqual(layer_n, "overlay")
                self.assertEqual(tuple(_decode_webp_rgba(wbn)[0, 0]), (77, 66, 55, 255))

            # CLI --verify shorthand with both base and overlay
            rc_v = mod.main(["--verify", "--pack", str(base_out), "--overlay", str(ov_out)])
            self.assertEqual(rc_v, 0)

    def test_collision_detection_and_tamper_rejection(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            wb = mod.encode_webp_lossless(bytes(28 * 28 * 4))
            h1 = mod.compute_icon_hash64(bytes(28 * 28 * 4))

            # Force a frameKey64 collision and confirm hard RuntimeError
            with mock.patch.object(mod, "compute_frame_key64", return_value=0x1122334455667788):
                with self.assertRaises(RuntimeError) as ctx:
                    mod.write_gmicon_pack(
                        root / "bad.bin",
                        {("item/a.img", 0): h1, ("item/b.img", 0): h1},
                        {h1: wb},
                        is_overlay=False,
                    )
                self.assertIn("frameKey64 collision", str(ctx.exception))

            # Write a valid pack then flip 1 byte in data region -> verify_integrity MUST fail
            good = root / "good.bin"
            mod.write_gmicon_pack(good, {("item/a.img", 0): h1}, {h1: wb}, is_overlay=False)
            raw = bytearray(good.read_bytes())
            raw[mod.GMICON_HEADER_SIZE + 12] ^= 0xFF
            tampered = root / "tampered.bin"
            tampered.write_bytes(bytes(raw))
            with mod.GMIconPackReader(tampered) as r:
                with self.assertRaises(ValueError) as vctx:
                    r.verify_integrity()
                self.assertIn("contentSHA256 mismatch", str(vctx.exception))


if __name__ == "__main__":
    unittest.main(verbosity=2)
