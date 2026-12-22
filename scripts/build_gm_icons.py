#!/usr/bin/env python3
"""Offline dual-layer NPK icon pack builder for GMICON01.

Decoupled from Script.pvf: addresses icons strictly by normalized
(img_path, frame_idx) -> iconHash64 -> lossless 28x28 RGBA WebP blob.

Supports:
  - --mode base    : Scan an ImagePacks2 directory (optionally scoped by
                     item-details GMITEM02 or items.json) to build a base pack.
  - --mode overlay : Pack 1..N incremental .NPK files into a compact overlay
                     patch pack that overrides base frames at lookup time.
  - --mode verify  : Integrity, sort-order, SHA-256, WebP, and coverage check
                     for a base pack and optional overlay pack.

Binary layout (GMICON01, little-endian, 0-CGO pread friendly):
  [0 .. 128)                     Header (128 B)
  [dataOffset .. frameTableOff)  Data Region (concatenated lossless WebP blobs)
  [frameTableOff .. blobTableOff) Frame Table (frameCount * 16 B, sorted by frameKey64)
  [blobTableOff .. totalSize)    Blob Table  (blobCount  * 24 B, sorted by iconHash64)
  contentSHA256 = SHA-256(file[dataOffset:totalSize])
                = SHA-256(data + frameTable + blobTable)
"""

from __future__ import annotations

import argparse
import bisect
import concurrent.futures
import hashlib
import io
import json
import os
import struct
import sys
import time
import tracemalloc
import zlib
from dataclasses import dataclass
from pathlib import Path
from typing import Dict, Iterable, List, Optional, Sequence, Set, Tuple

import numpy as np
from PIL import Image

# ---------------------------------------------------------------------------
# GMICON01 format constants
# ---------------------------------------------------------------------------

GMICON_MAGIC = b"GMICON01"
GMICON_VERSION = 1
GMICON_HEADER_SIZE = 128
GMICON_FRAME_REC_SIZE = 16  # <QQ : frameKey64, iconHash64
GMICON_BLOB_REC_SIZE = 24   # <QQII : iconHash64, dataOffset, dataLength, flags
GMICON_FLAG_OVERLAY = 1 << 0
GMICON_BLOB_FLAG_WEBP_LOSSLESS = 1 << 0

ICON_SIZE = 28

# Standard Neople NPK 256-byte XOR key for filename obfuscation
NPK_MAGIC = b"NeoplePack_Bill\x00"
IMG_MAGIC = b"Neople Img File\x00"
NPK_XOR_KEY = b"puchikon@neople dungeon and fighter " + (b"DNF" * 73) + b"\x00"
assert len(NPK_XOR_KEY) == 256
_NPK_XOR_ARR = np.frombuffer(NPK_XOR_KEY, dtype=np.uint8)

# IMG pixel/frame type constants
FMT_ARGB1555 = 0x0E
FMT_ARGB4444 = 0x0F
FMT_ARGB8888 = 0x10
FMT_LINK = 0x11
FMT_DXT1 = 0x12
FMT_DXT3 = 0x13
FMT_DXT5 = 0x14

COMP_NONE = 0x05
COMP_ZLIB = 0x06
COMP_DDS = 0x07

# GMITEM02 index constants
GMITEM02_MAGIC = b"GMITEM02"
GMITEM02_HEADER_SIZE = 128
GMITEM02_RECORD_SIZE = 48


# ---------------------------------------------------------------------------
# Hashing & normalization helpers (must match Go server contract verbatim)
# ---------------------------------------------------------------------------

def normalize_img_path(raw: str) -> str:
    """Normalize an IMG path to lowercase forward-slash form without 'sprite/'."""
    s = raw.strip().replace("\\", "/").lower()
    while "//" in s:
        s = s.replace("//", "/")
    s = s.lstrip("/")
    if s.startswith("sprite/"):
        s = s[len("sprite/"):]
    return s


def compute_frame_key64(norm_path: str, frame_idx: int) -> int:
    """first_8_bytes_LE(SHA256(norm_path + '\\x00' + str(frame_idx)))."""
    payload = f"{norm_path}\x00{int(frame_idx)}".encode("utf-8")
    digest = hashlib.sha256(payload).digest()
    return struct.unpack_from("<Q", digest, 0)[0]


def compute_icon_hash64(rgba_28x28: bytes) -> int:
    """first_8_bytes_LE(SHA256(rgba_28x28)). Formatted as 16-char lowercase hex."""
    digest = hashlib.sha256(rgba_28x28).digest()
    return struct.unpack_from("<Q", digest, 0)[0]


def format_icon_hash16(icon_hash64: int) -> str:
    return f"{icon_hash64:016x}"


# ---------------------------------------------------------------------------
# NPK reader
# ---------------------------------------------------------------------------

@dataclass(frozen=True)
class NPKEntry:
    npk_path: Path
    raw_name: str
    norm_path: str
    offset: int
    size: int


def _decode_npk_name(raw256: bytes) -> str:
    arr = np.frombuffer(raw256, dtype=np.uint8) ^ _NPK_XOR_ARR
    dec = arr.tobytes()
    zero = dec.find(0)
    if zero != -1:
        dec = dec[:zero]
    try:
        return dec.decode("euc-kr")
    except UnicodeDecodeError:
        return dec.decode("utf-8", errors="replace")


def read_npk_directory(npk_path: Path) -> List[NPKEntry]:
    """Read only the header/directory table of a single .NPK file."""
    entries: List[NPKEntry] = []
    with npk_path.open("rb") as f:
        magic = f.read(16)
        if magic != NPK_MAGIC:
            return entries
        cnt_bytes = f.read(4)
        if len(cnt_bytes) < 4:
            return entries
        count = struct.unpack("<I", cnt_bytes)[0]
        if count == 0 or count > 500_000:
            return entries
        table = f.read(count * 264)
        if len(table) < count * 264:
            count = len(table) // 264
        for i in range(count):
            base = i * 264
            off, sz = struct.unpack_from("<II", table, base)
            raw_name = _decode_npk_name(table[base + 8 : base + 264])
            norm = normalize_img_path(raw_name)
            entries.append(NPKEntry(npk_path=npk_path, raw_name=raw_name, norm_path=norm, offset=off, size=sz))
    return entries


# ---------------------------------------------------------------------------
# Pixel & DXT decoders (vectorized numpy, deterministic RGBA uint8)
# ---------------------------------------------------------------------------

def _decode_argb1555(raw: bytes, w: int, h: int) -> np.ndarray:
    need = w * h * 2
    if len(raw) < need:
        raise ValueError(f"ARGB1555 truncated: got {len(raw)} need {need}")
    px = np.frombuffer(raw[:need], dtype="<u2").reshape(h, w)
    a = ((px >> 15) & 0x01) * 255
    r5 = (px >> 10) & 0x1F
    g5 = (px >> 5) & 0x1F
    b5 = px & 0x1F
    r = (r5 << 3) | (r5 >> 2)
    g = (g5 << 3) | (g5 >> 2)
    b = (b5 << 3) | (b5 >> 2)
    return np.stack((r, g, b, a), axis=-1).astype(np.uint8)


def _decode_argb4444(raw: bytes, w: int, h: int) -> np.ndarray:
    need = w * h * 2
    if len(raw) < need:
        raise ValueError(f"ARGB4444 truncated: got {len(raw)} need {need}")
    px = np.frombuffer(raw[:need], dtype="<u2").reshape(h, w)
    a = ((px >> 12) & 0x0F) * 17
    r = ((px >> 8) & 0x0F) * 17
    g = ((px >> 4) & 0x0F) * 17
    b = (px & 0x0F) * 17
    return np.stack((r, g, b, a), axis=-1).astype(np.uint8)


def _decode_argb8888(raw: bytes, w: int, h: int) -> np.ndarray:
    need = w * h * 4
    if len(raw) < need:
        raise ValueError(f"ARGB8888 truncated: got {len(raw)} need {need}")
    bgra = np.frombuffer(raw[:need], dtype=np.uint8).reshape(h, w, 4)
    rgba = np.empty_like(bgra)
    rgba[..., 0] = bgra[..., 2]
    rgba[..., 1] = bgra[..., 1]
    rgba[..., 2] = bgra[..., 0]
    rgba[..., 3] = bgra[..., 3]
    return rgba


def _decode_v4_indexed(raw: bytes, w: int, h: int, palette_rgba: np.ndarray) -> np.ndarray:
    need = w * h
    if len(raw) < need:
        raise ValueError(f"V4 indexed truncated: got {len(raw)} need {need}")
    if len(palette_rgba) == 0:
        return np.zeros((h, w, 4), dtype=np.uint8)
    idx = np.frombuffer(raw[:need], dtype=np.uint8).reshape(h, w)
    safe_idx = np.minimum(idx, len(palette_rgba) - 1)
    out = palette_rgba[safe_idx]
    return out.astype(np.uint8, copy=False)


def _rgb565_to_rgb888(c: np.ndarray) -> Tuple[np.ndarray, np.ndarray, np.ndarray]:
    r5 = (c >> 11) & 0x1F
    g6 = (c >> 5) & 0x3F
    b5 = c & 0x1F
    r = ((r5 << 3) | (r5 >> 2)).astype(np.uint16)
    g = ((g6 << 2) | (g6 >> 4)).astype(np.uint16)
    b = ((b5 << 3) | (b5 >> 2)).astype(np.uint16)
    return r, g, b


def _decode_dxt_blocks(raw: bytes, w: int, h: int, fmt: int) -> np.ndarray:
    """Vectorized BC1 (DXT1), BC2 (DXT3), BC3 (DXT5) decoder -> (h, w, 4) uint8 RGBA."""
    if len(raw) >= 128 and raw[:4] == b"DDS ":
        raw = raw[128:]
    bw = max(1, (w + 3) // 4)
    bh = max(1, (h + 3) // 4)
    nblocks = bw * bh
    blk_size = 8 if fmt == FMT_DXT1 else 16
    need = nblocks * blk_size
    if len(raw) < need:
        raise ValueError(f"DXT(0x{fmt:x}) truncated: got {len(raw)} need {need}")

    buf = np.frombuffer(raw[:need], dtype=np.uint8).reshape(nblocks, blk_size)
    color_off = 0 if fmt == FMT_DXT1 else 8

    c0 = buf[:, color_off].astype(np.uint16) | (buf[:, color_off + 1].astype(np.uint16) << 8)
    c1 = buf[:, color_off + 2].astype(np.uint16) | (buf[:, color_off + 3].astype(np.uint16) << 8)
    r0, g0, b0 = _rgb565_to_rgb888(c0)
    r1, g1, b1 = _rgb565_to_rgb888(c1)

    rgb_lut = np.zeros((nblocks, 4, 3), dtype=np.uint16)
    rgb_lut[:, 0, 0], rgb_lut[:, 0, 1], rgb_lut[:, 0, 2] = r0, g0, b0
    rgb_lut[:, 1, 0], rgb_lut[:, 1, 1], rgb_lut[:, 1, 2] = r1, g1, b1

    if fmt == FMT_DXT1:
        gt = c0 > c1
        rgb_lut[:, 2, 0] = np.where(gt, (2 * r0 + r1) // 3, (r0 + r1) // 2)
        rgb_lut[:, 2, 1] = np.where(gt, (2 * g0 + g1) // 3, (g0 + g1) // 2)
        rgb_lut[:, 2, 2] = np.where(gt, (2 * b0 + b1) // 3, (b0 + b1) // 2)
        rgb_lut[:, 3, 0] = np.where(gt, (r0 + 2 * r1) // 3, 0)
        rgb_lut[:, 3, 1] = np.where(gt, (g0 + 2 * g1) // 3, 0)
        rgb_lut[:, 3, 2] = np.where(gt, (b0 + 2 * b1) // 3, 0)
    else:
        rgb_lut[:, 2, 0] = (2 * r0 + r1) // 3
        rgb_lut[:, 2, 1] = (2 * g0 + g1) // 3
        rgb_lut[:, 2, 2] = (2 * b0 + b1) // 3
        rgb_lut[:, 3, 0] = (r0 + 2 * r1) // 3
        rgb_lut[:, 3, 1] = (g0 + 2 * g1) // 3
        rgb_lut[:, 3, 2] = (b0 + 2 * b1) // 3

    bits = (
        buf[:, color_off + 4].astype(np.uint32)
        | (buf[:, color_off + 5].astype(np.uint32) << 8)
        | (buf[:, color_off + 6].astype(np.uint32) << 16)
        | (buf[:, color_off + 7].astype(np.uint32) << 24)
    )
    shifts = np.arange(0, 32, 2, dtype=np.uint32)
    cidx = ((bits[:, None] >> shifts[None, :]) & 0x03).astype(np.intp)
    row_idx = np.arange(nblocks)[:, None]
    rgb = rgb_lut[row_idx, cidx].astype(np.uint8)  # (nblocks, 16, 3)

    if fmt == FMT_DXT1:
        a = np.where((~gt[:, None]) & (cidx == 3), 0, 255).astype(np.uint8)
    elif fmt == FMT_DXT3:
        ab = buf[:, 0:8]  # 16 nibbles
        lo = (ab & 0x0F) * 17
        hi = ((ab >> 4) & 0x0F) * 17
        a = np.empty((nblocks, 16), dtype=np.uint8)
        a[:, 0::2] = lo
        a[:, 1::2] = hi
    elif fmt == FMT_DXT5:
        a0 = buf[:, 0].astype(np.uint16)
        a1 = buf[:, 1].astype(np.uint16)
        a_lut = np.zeros((nblocks, 8), dtype=np.uint16)
        a_lut[:, 0] = a0
        a_lut[:, 1] = a1
        agt = a0 > a1
        a_lut[:, 2] = np.where(agt, (6 * a0 + 1 * a1) // 7, (4 * a0 + 1 * a1) // 5)
        a_lut[:, 3] = np.where(agt, (5 * a0 + 2 * a1) // 7, (3 * a0 + 2 * a1) // 5)
        a_lut[:, 4] = np.where(agt, (4 * a0 + 3 * a1) // 7, (2 * a0 + 3 * a1) // 5)
        a_lut[:, 5] = np.where(agt, (3 * a0 + 4 * a1) // 7, (1 * a0 + 4 * a1) // 5)
        a_lut[:, 6] = np.where(agt, (2 * a0 + 5 * a1) // 7, 0)
        a_lut[:, 7] = np.where(agt, (1 * a0 + 6 * a1) // 7, 255)
        abits = np.zeros(nblocks, dtype=np.uint64)
        for k in range(6):
            abits |= buf[:, 2 + k].astype(np.uint64) << np.uint64(8 * k)
        ashifts = np.arange(0, 48, 3, dtype=np.uint64)
        aidx = ((abits[:, None] >> ashifts[None, :]) & np.uint64(7)).astype(np.intp)
        a = a_lut[row_idx, aidx].astype(np.uint8)
    else:
        raise ValueError(f"Unsupported DXT format 0x{fmt:x}")

    rgba = np.concatenate((rgb, a[:, :, None]), axis=-1)  # (nblocks, 16, 4)
    rgba = rgba.reshape(bh, bw, 4, 4, 4).transpose(0, 2, 1, 3, 4).reshape(bh * 4, bw * 4, 4)
    return rgba[:h, :w, :]


def _decode_pixel_surface(raw: bytes, fmt: int, w: int, h: int, palette_rgba: Optional[np.ndarray] = None) -> np.ndarray:
    if w <= 0 or h <= 0:
        return np.zeros((0, 0, 4), dtype=np.uint8)
    if palette_rgba is not None and fmt == FMT_ARGB1555:
        # In IMG V4, frame type is stored as 0x0E (14) while payload is 8-bit palette indices
        return _decode_v4_indexed(raw, w, h, palette_rgba)
    if fmt == FMT_ARGB1555:
        return _decode_argb1555(raw, w, h)
    if fmt == FMT_ARGB4444:
        return _decode_argb4444(raw, w, h)
    if fmt == FMT_ARGB8888:
        return _decode_argb8888(raw, w, h)
    if fmt in (FMT_DXT1, FMT_DXT3, FMT_DXT5):
        return _decode_dxt_blocks(raw, w, h, fmt)
    raise ValueError(f"Unsupported pixel format 0x{fmt:x}")


# ---------------------------------------------------------------------------
# IMG V2 / V4 / V5 parser
# ---------------------------------------------------------------------------

@dataclass
class FrameMeta:
    index: int
    ftype: int
    comp: int = 0
    w: int = 0
    h: int = 0
    size: int = 0
    x: int = 0
    y: int = 0
    canvas_w: int = 0
    canvas_h: int = 0
    link_target: int = -1
    # V5 DDS atlas fields
    dds_idx: int = -1
    left: int = 0
    top: int = 0
    right: int = 0
    bottom: int = 0
    rotate: int = 0
    # Computed byte offset inside IMG buffer for inline payloads
    payload_offset: int = 0


@dataclass
class DDSEntry:
    fmt: int
    index: int
    comp_size: int
    raw_size: int
    w: int
    h: int
    payload_offset: int


class ParsedIMG:
    """In-memory parser for a single Neople Img File (V2 / V4 / V5)."""

    def __init__(self, blob: bytes) -> None:
        self.blob = blob
        if len(blob) < 32 or blob[:16] != IMG_MAGIC:
            raise ValueError("Not a valid Neople Img File")
        self.index_size, self.unknown1, self.version, self.frame_count = struct.unpack_from("<IIII", blob, 16)
        self.palette: Optional[np.ndarray] = None
        self.dds_entries: List[DDSEntry] = []
        self._dds_cache: Dict[int, np.ndarray] = {}
        self.frames: List[FrameMeta] = []

        if self.version == 2:
            self._parse_v2_or_v4(is_v4=False)
        elif self.version == 4:
            self._parse_v2_or_v4(is_v4=True)
        elif self.version == 5:
            self._parse_v5()
        else:
            raise ValueError(f"Unsupported IMG version {self.version}")

    def _parse_v2_or_v4(self, is_v4: bool) -> None:
        off = 32
        if is_v4:
            pal_count = struct.unpack_from("<I", self.blob, off)[0]
            off += 4
            pal_bytes = self.blob[off : off + pal_count * 4]
            self.palette = np.frombuffer(pal_bytes, dtype=np.uint8).reshape(pal_count, 4).copy()
            off += pal_count * 4

        frames: List[FrameMeta] = []
        for idx in range(self.frame_count):
            ftype = struct.unpack_from("<I", self.blob, off)[0]
            if ftype == FMT_LINK:
                link_idx = struct.unpack_from("<i", self.blob, off + 4)[0]
                frames.append(FrameMeta(index=idx, ftype=ftype, link_target=link_idx))
                off += 8
            else:
                comp, w, h, sz, x, y, cw, ch = struct.unpack_from("<IIIIiiII", self.blob, off + 4)
                frames.append(
                    FrameMeta(
                        index=idx, ftype=ftype, comp=comp, w=w, h=h, size=sz,
                        x=x, y=y, canvas_w=cw, canvas_h=ch,
                    )
                )
                off += 36

        # Payload region immediately follows frame headers
        data_cur = off
        for fm in frames:
            if fm.ftype != FMT_LINK:
                if fm.comp == COMP_NONE and fm.size == 0:
                    bpp = 1 if is_v4 else (4 if fm.ftype == FMT_ARGB8888 else 2)
                    fm.size = fm.w * fm.h * bpp
                fm.payload_offset = data_cur
                data_cur += fm.size
        self.frames = frames

    def _parse_v5(self) -> None:
        dds_count, _file_size, pal_count = struct.unpack_from("<III", self.blob, 32)
        off = 44
        if pal_count > 0:
            pal_bytes = self.blob[off : off + pal_count * 4]
            self.palette = np.frombuffer(pal_bytes, dtype=np.uint8).reshape(pal_count, 4).copy()
            off += pal_count * 4

        dds_raw_meta: List[Tuple[int, int, int, int, int, int]] = []
        for _ in range(dds_count):
            _unk, fmt, d_idx, comp_sz, raw_sz, w, h = struct.unpack_from("<IIIIIII", self.blob, off)
            dds_raw_meta.append((fmt, d_idx, comp_sz, raw_sz, w, h))
            off += 28

        frames: List[FrameMeta] = []
        for idx in range(self.frame_count):
            ftype = struct.unpack_from("<I", self.blob, off)[0]
            if ftype == FMT_LINK:
                link_idx = struct.unpack_from("<i", self.blob, off + 4)[0]
                frames.append(FrameMeta(index=idx, ftype=ftype, link_target=link_idx))
                off += 8
            else:
                comp, w, h, sz, x, y, cw, ch = struct.unpack_from("<IIIIiiII", self.blob, off + 4)
                if comp == COMP_DDS:
                    _keep, dds_idx, left, top, right, bottom, rotate = struct.unpack_from("<7I", self.blob, off + 36)
                    frames.append(
                        FrameMeta(
                            index=idx, ftype=ftype, comp=comp, w=w, h=h, size=sz,
                            x=x, y=y, canvas_w=cw, canvas_h=ch,
                            dds_idx=dds_idx, left=left, top=top, right=right, bottom=bottom, rotate=rotate,
                        )
                    )
                    off += 64
                else:
                    frames.append(
                        FrameMeta(
                            index=idx, ftype=ftype, comp=comp, w=w, h=h, size=sz,
                            x=x, y=y, canvas_w=cw, canvas_h=ch,
                        )
                    )
                    off += 36

        # After frame table: DDS compressed payloads, then inline non-DDS frame payloads
        data_cur = off
        for fmt, d_idx, comp_sz, raw_sz, w, h in dds_raw_meta:
            self.dds_entries.append(
                DDSEntry(fmt=fmt, index=d_idx, comp_size=comp_sz, raw_size=raw_sz, w=w, h=h, payload_offset=data_cur)
            )
            data_cur += comp_sz

        for fm in frames:
            if fm.ftype != FMT_LINK and fm.comp != COMP_DDS:
                if fm.comp == COMP_NONE and fm.size == 0:
                    bpp = 4 if fm.ftype == FMT_ARGB8888 else 2
                    fm.size = fm.w * fm.h * bpp
                fm.payload_offset = data_cur
                data_cur += fm.size
        self.frames = frames

    def _get_dds_rgba(self, dds_idx: int) -> np.ndarray:
        cached = self._dds_cache.get(dds_idx)
        if cached is not None:
            return cached
        if dds_idx < 0 or dds_idx >= len(self.dds_entries):
            raise IndexError(f"DDS index {dds_idx} out of range ({len(self.dds_entries)})")
        de = self.dds_entries[dds_idx]
        comp_buf = self.blob[de.payload_offset : de.payload_offset + de.comp_size]
        raw = zlib.decompress(comp_buf) if de.comp_size != de.raw_size or comp_buf[:2] in (b"\x78\x9c", b"\x78\x01", b"\x78\xda") else comp_buf
        rgba = _decode_pixel_surface(raw, de.fmt, de.w, de.h)
        self._dds_cache[dds_idx] = rgba
        return rgba

    def resolve_frame_meta(self, frame_idx: int, max_depth: int = 16) -> FrameMeta:
        cur = frame_idx
        for _ in range(max_depth):
            if cur < 0 or cur >= len(self.frames):
                raise IndexError(f"frame index {cur} out of range ({len(self.frames)})")
            fm = self.frames[cur]
            if fm.ftype != FMT_LINK:
                return fm
            if fm.link_target == cur:
                raise ValueError(f"self-referencing LINK at frame {cur}")
            cur = fm.link_target
        raise ValueError(f"LINK chain exceeded depth {max_depth} starting at frame {frame_idx}")

    def decode_frame_rgba(self, frame_idx: int) -> Tuple[np.ndarray, FrameMeta]:
        fm = self.resolve_frame_meta(frame_idx)
        if fm.w <= 0 or fm.h <= 0:
            return np.zeros((0, 0, 4), dtype=np.uint8), fm

        if self.version == 5 and fm.comp == COMP_DDS:
            atlas = self._get_dds_rgba(fm.dds_idx)
            # Clamp rect safely to atlas bounds
            ah, aw = atlas.shape[:2]
            l = max(0, min(fm.left, aw))
            t = max(0, min(fm.top, ah))
            r = max(l, min(fm.right, aw))
            b = max(t, min(fm.bottom, ah))
            tile = atlas[t:b, l:r, :]
            if fm.rotate != 0:
                # V5 rotated tiles are stored rotated 90 deg CW -> rotate 90 deg CCW to restore
                tile = np.rot90(tile, k=1)
            return np.ascontiguousarray(tile), fm

        chunk = self.blob[fm.payload_offset : fm.payload_offset + fm.size]
        if fm.comp == COMP_ZLIB:
            raw = zlib.decompress(chunk)
        elif fm.comp == COMP_NONE:
            raw = chunk
        else:
            raise ValueError(f"Unsupported compression flag {fm.comp} on frame {frame_idx}")
        pal = self.palette if self.version == 4 else None
        rgba = _decode_pixel_surface(raw, fm.ftype, fm.w, fm.h, palette_rgba=pal)
        return rgba, fm


# ---------------------------------------------------------------------------
# 28x28 centered RGBA normalization + lossless WebP encoder
# ---------------------------------------------------------------------------

def normalize_to_28x28_rgba(rgba: np.ndarray, fm: FrameMeta) -> bytes:
    """Normalize a decoded sprite into an exact 28x28 RGBA byte buffer."""
    canvas = np.zeros((ICON_SIZE, ICON_SIZE, 4), dtype=np.uint8)
    if rgba.size == 0 or rgba.shape[0] == 0 or rgba.shape[1] == 0:
        return canvas.tobytes()

    h, w = rgba.shape[:2]
    # Fast exact placement when original frame canvas is already 28x28 and sprite fits cleanly
    if (
        fm.canvas_w == ICON_SIZE
        and fm.canvas_h == ICON_SIZE
        and fm.x >= 0
        and fm.y >= 0
        and fm.x + w <= ICON_SIZE
        and fm.y + h <= ICON_SIZE
    ):
        canvas[fm.y : fm.y + h, fm.x : fm.x + w, :] = rgba
        return canvas.tobytes()

    if w <= ICON_SIZE and h <= ICON_SIZE:
        dx = (ICON_SIZE - w) // 2
        dy = (ICON_SIZE - h) // 2
        canvas[dy : dy + h, dx : dx + w, :] = rgba
        return canvas.tobytes()

    # Oversized icon: scale down preserving aspect ratio with high-quality Lanczos, then center
    pil_img = Image.fromarray(rgba, mode="RGBA")
    scale = min(ICON_SIZE / w, ICON_SIZE / h)
    nw = max(1, int(round(w * scale)))
    nh = max(1, int(round(h * scale)))
    resized = pil_img.resize((nw, nh), Image.Resampling.LANCZOS)
    dx = (ICON_SIZE - nw) // 2
    dy = (ICON_SIZE - nh) // 2
    out = Image.new("RGBA", (ICON_SIZE, ICON_SIZE), (0, 0, 0, 0))
    out.paste(resized, (dx, dy))
    return out.tobytes()


def encode_webp_lossless(rgba_28x28: bytes, method: int = 4) -> bytes:
    img = Image.frombytes("RGBA", (ICON_SIZE, ICON_SIZE), rgba_28x28)
    buf = io.BytesIO()
    img.save(buf, format="WEBP", lossless=True, quality=100, method=method)
    return buf.getvalue()


# ---------------------------------------------------------------------------
# Catalog reference loaders (optional; keeps tool decoupled from Script.pvf)
# ---------------------------------------------------------------------------

@dataclass
class CatalogStats:
    source_path: str
    total_items: int
    items_with_icon: int
    items_without_icon: int
    refs_by_path: Dict[str, Set[int]]
    item_refs: List[Tuple[int, str, str, int]]  # (item_id, name, norm_path, frame_idx)


def load_refs_from_item_details(bin_path: Path) -> CatalogStats:
    """Read (iconPath, iconIndex) references from a GMITEM02 binary index."""
    refs: Dict[str, Set[int]] = {}
    item_refs: List[Tuple[int, str, str, int]] = []
    total = 0
    with_icon = 0
    without_icon = 0

    with bin_path.open("rb") as f:
        hdr = f.read(GMITEM02_HEADER_SIZE)
        if len(hdr) < GMITEM02_HEADER_SIZE or hdr[:8] != GMITEM02_MAGIC:
            raise ValueError(f"{bin_path}: invalid GMITEM02 header")
        count, idx_off, fsize, _ver = struct.unpack_from("<QQQQ", hdr, 40)
        f.seek(idx_off)
        idx_buf = f.read(count * GMITEM02_RECORD_SIZE)
        if len(idx_buf) < count * GMITEM02_RECORD_SIZE:
            raise ValueError(f"{bin_path}: truncated GMITEM02 index")

        for i in range(count):
            item_id, length, off = struct.unpack_from("<IIQ", idx_buf, i * GMITEM02_RECORD_SIZE)
            f.seek(off)
            raw = zlib.decompress(f.read(length))
            obj = json.loads(raw)
            it = obj.get("item") if isinstance(obj, dict) else None
            if not isinstance(it, dict):
                it = obj if isinstance(obj, dict) else {}
            total += 1
            ip = it.get("iconPath") or ""
            ix = it.get("iconIndex")
            name = it.get("name") or ""
            if ip and ix is not None and int(ix) >= 0:
                norm = normalize_img_path(str(ip))
                fidx = int(ix)
                with_icon += 1
                s = refs.get(norm)
                if s is None:
                    refs[norm] = {fidx}
                else:
                    s.add(fidx)
                item_refs.append((int(item_id), str(name), norm, fidx))
            else:
                without_icon += 1

    return CatalogStats(
        source_path=str(bin_path),
        total_items=total,
        items_with_icon=with_icon,
        items_without_icon=without_icon,
        refs_by_path=refs,
        item_refs=item_refs,
    )


def load_refs_from_items_json(json_path: Path) -> CatalogStats:
    """Read (iconPath, iconIndex) references from an items.json catalog."""
    data = json.loads(json_path.read_text(encoding="utf-8"))
    entries = data.get("entries", data) if isinstance(data, dict) else data
    if not isinstance(entries, list):
        raise ValueError(f"{json_path}: expected list or object with 'entries'")

    refs: Dict[str, Set[int]] = {}
    item_refs: List[Tuple[int, str, str, int]] = []
    total = 0
    with_icon = 0
    without_icon = 0
    for ent in entries:
        if not isinstance(ent, dict):
            continue
        total += 1
        ip = ent.get("iconPath") or ""
        ix = ent.get("iconIndex")
        item_id = int(ent.get("itemId", 0) or 0)
        name = str(ent.get("name") or "")
        if ip and ix is not None and int(ix) >= 0:
            norm = normalize_img_path(str(ip))
            fidx = int(ix)
            with_icon += 1
            refs.setdefault(norm, set()).add(fidx)
            item_refs.append((item_id, name, norm, fidx))
        else:
            without_icon += 1

    return CatalogStats(
        source_path=str(json_path),
        total_items=total,
        items_with_icon=with_icon,
        items_without_icon=without_icon,
        refs_by_path=refs,
        item_refs=item_refs,
    )


# ---------------------------------------------------------------------------
# Incremental disk cache (optional, speeds up repeated builds)
# ---------------------------------------------------------------------------

class BuildCache:
    """Lightweight disk cache keyed by (npk_size, npk_mtime_ns, norm_img_path)."""

    def __init__(self, cache_dir: Optional[Path]) -> None:
        self.cache_dir = cache_dir
        if cache_dir is not None:
            cache_dir.mkdir(parents=True, exist_ok=True)
            (cache_dir / "blobs").mkdir(exist_ok=True)

    def _entry_meta_path(self, npk_path: Path, norm_img_path: str) -> Optional[Path]:
        if self.cache_dir is None:
            return None
        st = npk_path.stat()
        key = hashlib.sha256(
            f"{npk_path.name}|{st.st_size}|{st.st_mtime_ns}|{norm_img_path}".encode("utf-8")
        ).hexdigest()
        return self.cache_dir / f"img_{key[:24]}.json"

    def load_img_frames(
        self,
        npk_path: Path,
        norm_img_path: str,
        wanted_frames: Optional[Set[int]] = None,
    ) -> Optional[Dict[int, Tuple[int, bytes]]]:
        meta_path = self._entry_meta_path(npk_path, norm_img_path)
        if meta_path is None or not meta_path.exists():
            return None
        try:
            meta = json.loads(meta_path.read_text(encoding="utf-8"))
            is_complete = bool(meta.get("complete", False))
            frames_map = meta.get("frames", {})
            if wanted_frames is None and not is_complete:
                return None
            target_keys = (
                [str(i) for i in sorted(wanted_frames)]
                if wanted_frames is not None
                else list(frames_map.keys())
            )
            out: Dict[int, Tuple[int, bytes]] = {}
            for fidx_s in target_keys:
                h16 = frames_map.get(fidx_s)
                if not h16:
                    return None
                bp = self.cache_dir / "blobs" / f"{h16}.webp"
                if not bp.exists():
                    return None
                out[int(fidx_s)] = (int(h16, 16), bp.read_bytes())
            return out
        except Exception:
            return None

    def save_img_frames(
        self,
        npk_path: Path,
        norm_img_path: str,
        frames: Dict[int, Tuple[int, bytes]],
        complete: bool,
    ) -> None:
        meta_path = self._entry_meta_path(npk_path, norm_img_path)
        if meta_path is None:
            return
        frames_map: Dict[str, str] = {}
        if meta_path.exists():
            try:
                old = json.loads(meta_path.read_text(encoding="utf-8"))
                frames_map.update(old.get("frames", {}))
                complete = complete or bool(old.get("complete", False))
            except Exception:
                pass
        for fidx, (h64, webp_bytes) in frames.items():
            h16 = format_icon_hash16(h64)
            frames_map[str(fidx)] = h16
            bp = self.cache_dir / "blobs" / f"{h16}.webp"
            if not bp.exists():
                bp.write_bytes(webp_bytes)
        meta_path.write_text(
            json.dumps({"complete": complete, "frames": frames_map}),
            encoding="utf-8",
        )


# ---------------------------------------------------------------------------
# GMICON01 writer & reader/verifier
# ---------------------------------------------------------------------------

def write_gmicon_pack(
    output_path: Path,
    frame_map: Dict[Tuple[str, int], int],
    blob_webp: Dict[int, bytes],
    is_overlay: bool,
) -> Dict[str, object]:
    """Serialize deduplicated frames & WebP blobs into a GMICON01 binary file."""
    # 1. Compute frameKey64 and detect any 64-bit collision explicitly
    key_to_ref: Dict[int, Tuple[str, int]] = {}
    frame_records: List[Tuple[int, int]] = []
    for (norm_path, fidx), icon_hash64 in frame_map.items():
        if icon_hash64 not in blob_webp:
            raise ValueError(f"Missing WebP blob for iconHash64={format_icon_hash16(icon_hash64)}")
        fk64 = compute_frame_key64(norm_path, fidx)
        prev = key_to_ref.get(fk64)
        if prev is not None and prev != (norm_path, fidx):
            raise RuntimeError(
                f"frameKey64 collision detected: 0x{fk64:016x} for {prev!r} vs {(norm_path, fidx)!r}"
            )
        key_to_ref[fk64] = (norm_path, fidx)
        frame_records.append((fk64, icon_hash64))

    frame_records.sort(key=lambda r: r[0])

    # 2. Sort blobs by iconHash64 and compute contiguous offsets
    sorted_hashes = sorted(blob_webp.keys())
    data_offset = GMICON_HEADER_SIZE
    cur_off = data_offset
    blob_records: List[Tuple[int, int, int, int]] = []
    data_chunks: List[bytes] = []
    for h64 in sorted_hashes:
        wb = blob_webp[h64]
        blob_records.append((h64, cur_off, len(wb), GMICON_BLOB_FLAG_WEBP_LOSSLESS))
        data_chunks.append(wb)
        cur_off += len(wb)

    frame_table_offset = cur_off
    frame_table_bytes = bytearray(len(frame_records) * GMICON_FRAME_REC_SIZE)
    for i, (fk64, h64) in enumerate(frame_records):
        struct.pack_into("<QQ", frame_table_bytes, i * GMICON_FRAME_REC_SIZE, fk64, h64)

    blob_table_offset = frame_table_offset + len(frame_table_bytes)
    blob_table_bytes = bytearray(len(blob_records) * GMICON_BLOB_REC_SIZE)
    for i, (h64, doff, dlen, bflags) in enumerate(blob_records):
        struct.pack_into("<QQII", blob_table_bytes, i * GMICON_BLOB_REC_SIZE, h64, doff, dlen, bflags)

    total_size = blob_table_offset + len(blob_table_bytes)

    # 3. Compute contentSHA256 over (data + frameTable + blobTable) == file[dataOffset:totalSize]
    content_hasher = hashlib.sha256()
    for ch in data_chunks:
        content_hasher.update(ch)
    content_hasher.update(frame_table_bytes)
    content_hasher.update(blob_table_bytes)
    content_sha = content_hasher.digest()

    flags = GMICON_FLAG_OVERLAY if is_overlay else 0
    header = struct.pack(
        "<8sIIQQQQQQ32s32s",
        GMICON_MAGIC,
        GMICON_VERSION,
        flags,
        len(frame_records),
        frame_table_offset,
        len(blob_records),
        blob_table_offset,
        data_offset,
        total_size,
        content_sha,
        b"\x00" * 32,
    )
    assert len(header) == GMICON_HEADER_SIZE

    output_path.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = output_path.with_suffix(output_path.suffix + ".tmp")
    file_hasher = hashlib.sha256()
    with tmp_path.open("wb") as f:
        f.write(header)
        file_hasher.update(header)
        for ch in data_chunks:
            f.write(ch)
            file_hasher.update(ch)
        f.write(frame_table_bytes)
        file_hasher.update(frame_table_bytes)
        f.write(blob_table_bytes)
        file_hasher.update(blob_table_bytes)
    os.replace(tmp_path, output_path)

    return {
        "path": str(output_path),
        "format": "GMICON01",
        "version": GMICON_VERSION,
        "mode": "overlay" if is_overlay else "base",
        "flags": flags,
        "frameCount": len(frame_records),
        "blobCount": len(blob_records),
        "dataBytes": frame_table_offset - data_offset,
        "frameTableOffset": frame_table_offset,
        "blobTableOffset": blob_table_offset,
        "dataOffset": data_offset,
        "totalSize": total_size,
        "contentSHA256": content_sha.hex(),
        "fileSHA256": file_hasher.hexdigest(),
    }


class GMIconPackReader:
    """Read-only random-access reader for a GMICON01 file (mirrors Go server lookup)."""

    def __init__(self, path: Path) -> None:
        self.path = path
        self._fp = path.open("rb")
        hdr = self._fp.read(GMICON_HEADER_SIZE)
        if len(hdr) != GMICON_HEADER_SIZE:
            self.close()
            raise ValueError(f"{path}: truncated header")
        (
            magic,
            self.version,
            self.flags,
            self.frame_count,
            self.frame_table_offset,
            self.blob_count,
            self.blob_table_offset,
            self.data_offset,
            self.total_size,
            self.content_sha256,
            self.reserved,
        ) = struct.unpack("<8sIIQQQQQQ32s32s", hdr)

        if magic != GMICON_MAGIC:
            self.close()
            raise ValueError(f"{path}: invalid magic {magic!r}")
        if self.version != GMICON_VERSION:
            self.close()
            raise ValueError(f"{path}: unsupported version {self.version}")
        actual_size = path.stat().st_size
        if actual_size != self.total_size:
            self.close()
            raise ValueError(f"{path}: size mismatch header={self.total_size} actual={actual_size}")
        if self.data_offset != GMICON_HEADER_SIZE:
            self.close()
            raise ValueError(f"{path}: unexpected dataOffset {self.data_offset}")
        if self.frame_table_offset + self.frame_count * GMICON_FRAME_REC_SIZE != self.blob_table_offset:
            self.close()
            raise ValueError(f"{path}: frameTable bounds mismatch")
        if self.blob_table_offset + self.blob_count * GMICON_BLOB_REC_SIZE != self.total_size:
            self.close()
            raise ValueError(f"{path}: blobTable bounds mismatch")

        # Load tables into compact memory views for O(log N) binary search
        self._fp.seek(self.frame_table_offset)
        ft_buf = self._fp.read(self.frame_count * GMICON_FRAME_REC_SIZE)
        self._frame_keys: List[int] = []
        self._frame_hashes: List[int] = []
        for i in range(self.frame_count):
            fk, ih = struct.unpack_from("<QQ", ft_buf, i * GMICON_FRAME_REC_SIZE)
            self._frame_keys.append(fk)
            self._frame_hashes.append(ih)

        self._fp.seek(self.blob_table_offset)
        bt_buf = self._fp.read(self.blob_count * GMICON_BLOB_REC_SIZE)
        self._blob_hashes: List[int] = []
        self._blob_meta: List[Tuple[int, int, int]] = []
        for i in range(self.blob_count):
            ih, doff, dlen, bf = struct.unpack_from("<QQII", bt_buf, i * GMICON_BLOB_REC_SIZE)
            self._blob_hashes.append(ih)
            self._blob_meta.append((doff, dlen, bf))

    def close(self) -> None:
        if self._fp and not self._fp.closed:
            self._fp.close()

    def __enter__(self) -> "GMIconPackReader":
        return self

    def __exit__(self, *_args: object) -> None:
        self.close()

    @property
    def is_overlay(self) -> bool:
        return bool(self.flags & GMICON_FLAG_OVERLAY)

    def verify_integrity(self, deep_decode_limit: int = 0) -> Dict[str, object]:
        # 1. Verify contentSHA256 over [dataOffset:totalSize]
        h = hashlib.sha256()
        self._fp.seek(self.data_offset)
        rem = self.total_size - self.data_offset
        while rem > 0:
            chunk = self._fp.read(min(1 << 20, rem))
            if not chunk:
                raise ValueError("Unexpected EOF while verifying contentSHA256")
            h.update(chunk)
            rem -= len(chunk)
        if h.digest() != self.content_sha256:
            raise ValueError(
                f"contentSHA256 mismatch: expected={self.content_sha256.hex()} actual={h.hexdigest()}"
            )

        # 2. Verify strict ascending order & zero duplicates
        for i in range(1, len(self._frame_keys)):
            if self._frame_keys[i] <= self._frame_keys[i - 1]:
                raise ValueError(f"frameTable not strictly sorted at index {i}")
        for i in range(1, len(self._blob_hashes)):
            if self._blob_hashes[i] <= self._blob_hashes[i - 1]:
                raise ValueError(f"blobTable not strictly sorted at index {i}")

        # 3. Verify every frame points to an existing blob
        blob_set = set(self._blob_hashes)
        for i, ih in enumerate(self._frame_hashes):
            if ih not in blob_set:
                raise ValueError(f"frameTable[{i}] references missing iconHash64={format_icon_hash16(ih)}")

        # 4. Verify every blob offset/length & RIFF WEBP magic (and optional Pillow decode)
        decoded_ok = 0
        for i, (doff, dlen, _bf) in enumerate(self._blob_meta):
            if doff < self.data_offset or dlen < 12 or doff + dlen > self.frame_table_offset:
                raise ValueError(f"blobTable[{i}] out-of-bounds off={doff} len={dlen}")
            self._fp.seek(doff)
            head = self._fp.read(min(dlen, 12))
            if head[:4] != b"RIFF" or head[8:12] != b"WEBP":
                raise ValueError(f"blobTable[{i}] invalid WebP header: {head!r}")
            if deep_decode_limit > 0 and decoded_ok < deep_decode_limit:
                self._fp.seek(doff)
                raw = self._fp.read(dlen)
                with Image.open(io.BytesIO(raw)) as im:
                    if im.size != (ICON_SIZE, ICON_SIZE):
                        raise ValueError(f"blobTable[{i}] unexpected size {im.size}")
                    im.load()
                decoded_ok += 1

        return {
            "path": str(self.path),
            "mode": "overlay" if self.is_overlay else "base",
            "version": self.version,
            "frameCount": self.frame_count,
            "blobCount": self.blob_count,
            "totalSize": self.total_size,
            "contentSHA256": self.content_sha256.hex(),
            "deepDecodedBlobs": decoded_ok,
            "integrity": "OK",
        }

    def lookup_hash(self, norm_path: str, frame_idx: int) -> Optional[int]:
        fk = compute_frame_key64(norm_path, frame_idx)
        pos = bisect.bisect_left(self._frame_keys, fk)
        if pos < len(self._frame_keys) and self._frame_keys[pos] == fk:
            return self._frame_hashes[pos]
        return None

    def read_webp_by_hash(self, icon_hash64: int) -> Optional[bytes]:
        pos = bisect.bisect_left(self._blob_hashes, icon_hash64)
        if pos < len(self._blob_hashes) and self._blob_hashes[pos] == icon_hash64:
            doff, dlen, _bf = self._blob_meta[pos]
            self._fp.seek(doff)
            return self._fp.read(dlen)
        return None

    def read_webp(self, norm_path: str, frame_idx: int) -> Optional[Tuple[int, bytes]]:
        ih = self.lookup_hash(norm_path, frame_idx)
        if ih is None:
            return None
        wb = self.read_webp_by_hash(ih)
        if wb is None:
            return None
        return ih, wb


class LayeredIconStore:
    """Overlay-first reader matching GMService runtime precedence."""

    def __init__(self, base: Optional[GMIconPackReader], overlay: Optional[GMIconPackReader] = None) -> None:
        self.base = base
        self.overlay = overlay

    def lookup(self, img_path: str, frame_idx: int) -> Optional[Tuple[str, int, bytes]]:
        norm = normalize_img_path(img_path)
        if self.overlay is not None:
            hit = self.overlay.read_webp(norm, frame_idx)
            if hit is not None:
                return "overlay", hit[0], hit[1]
        if self.base is not None:
            hit = self.base.read_webp(norm, frame_idx)
            if hit is not None:
                return "base", hit[0], hit[1]
        return None


# ---------------------------------------------------------------------------
# Core extraction & packing pipeline
# ---------------------------------------------------------------------------

def _is_default_item_img(norm_path: str) -> bool:
    """Heuristic for --mode base when no catalog filter is provided."""
    return (
        norm_path.startswith("item/")
        or norm_path.startswith("interface/icon/")
        or norm_path.startswith("interface2/icon/")
    )


def _extract_img_frames(
    entry: NPKEntry,
    wanted_frames: Optional[Set[int]],
    webp_method: int,
    cache: Optional[BuildCache],
) -> Tuple[str, int, Dict[int, Tuple[int, bytes, Optional[bytes]]], List[Tuple[int, str]]]:
    """Extract and encode frames from one IMG inside one NPK.

    Returns:
      (norm_path, img_version, {frame_idx: (iconHash64, webp_bytes, rgba_or_None)}, errors)
    """
    errors: List[Tuple[int, str]] = []
    if cache is not None:
        cached = cache.load_img_frames(entry.npk_path, entry.norm_path, wanted_frames=wanted_frames)
        if cached is not None:
            return (
                entry.norm_path,
                -1,
                {fi: (h64, wb, None) for fi, (h64, wb) in cached.items()},
                errors,
            )

    with entry.npk_path.open("rb") as f:
        f.seek(entry.offset)
        blob = f.read(entry.size)

    try:
        parsed = ParsedIMG(blob)
    except Exception as exc:
        return entry.norm_path, -1, {}, [(-1, f"parse_img_failed: {exc}")]

    if wanted_frames is None:
        indices = range(parsed.frame_count)
    else:
        indices = sorted(wanted_frames)

    results: Dict[int, Tuple[int, bytes, Optional[bytes]]] = {}
    local_rgba_by_hash: Dict[int, bytes] = {}
    local_webp_by_hash: Dict[int, bytes] = {}

    for fidx in indices:
        if fidx < 0 or fidx >= parsed.frame_count:
            errors.append((fidx, f"frame_out_of_range (frame_count={parsed.frame_count})"))
            continue
        try:
            rgba, fm = parsed.decode_frame_rgba(fidx)
            norm_rgba = normalize_to_28x28_rgba(rgba, fm)
            h64 = compute_icon_hash64(norm_rgba)
            prev_rgba = local_rgba_by_hash.get(h64)
            if prev_rgba is not None:
                if prev_rgba != norm_rgba:
                    raise RuntimeError(f"iconHash64 collision inside {entry.norm_path} frame {fidx}")
                wb = local_webp_by_hash[h64]
            else:
                wb = encode_webp_lossless(norm_rgba, method=webp_method)
                local_rgba_by_hash[h64] = norm_rgba
                local_webp_by_hash[h64] = wb
            results[fidx] = (h64, wb, norm_rgba)
        except Exception as exc:
            errors.append((fidx, f"decode_failed: {exc}"))

    if cache is not None and not errors:
        cache.save_img_frames(
            entry.npk_path,
            entry.norm_path,
            {fi: (h64, wb) for fi, (h64, wb, _rgba) in results.items()},
            complete=(wanted_frames is None),
        )
    return entry.norm_path, parsed.version, results, errors


def build_pack(
    mode: str,
    npk_entries: Dict[str, NPKEntry],
    wanted_by_path: Optional[Dict[str, Set[int]]],
    catalog: Optional[CatalogStats],
    output_path: Path,
    manifest_path: Optional[Path],
    workers: int,
    webp_method: int,
    cache_dir: Optional[Path],
    pack_all_matched_frames: bool,
    t_start: float,
    npk_scan_elapsed: float,
    total_npks_scanned: int,
) -> Dict[str, object]:
    """Run parallel extraction, global collision-checked dedup, and write GMICON01."""
    cache = BuildCache(cache_dir)
    jobs: List[Tuple[NPKEntry, Optional[Set[int]]]] = []

    if wanted_by_path is not None:
        for norm_path, entry in sorted(npk_entries.items()):
            wanted = None if pack_all_matched_frames else wanted_by_path.get(norm_path)
            if pack_all_matched_frames or wanted:
                jobs.append((entry, wanted))
    else:
        for norm_path, entry in sorted(npk_entries.items()):
            jobs.append((entry, None))

    t_extract_start = time.perf_counter()
    frame_map: Dict[Tuple[str, int], int] = {}
    blob_webp: Dict[int, bytes] = {}
    blob_rgba_sha256: Dict[int, bytes] = {}  # full 32-byte SHA-256 to guarantee 0 hash collision globally!
    version_counts: Dict[str, int] = {}
    decode_errors: List[Dict[str, object]] = []
    hit_npks: Set[str] = set()

    def _run_one(job: Tuple[NPKEntry, Optional[Set[int]]]):
        ent, wset = job
        return ent.npk_path.name, _extract_img_frames(ent, wset, webp_method, cache)

    if workers <= 1 or len(jobs) <= 1:
        it = (_run_one(j) for j in jobs)
        for npk_name, (norm_path, ver, res, errs) in it:
            hit_npks.add(npk_name)
            vkey = f"V{ver}" if ver >= 0 else "cached"
            version_counts[vkey] = version_counts.get(vkey, 0) + 1
            for fidx, (h64, wb, rgba) in res.items():
                if rgba is not None:
                    full_sha = hashlib.sha256(rgba).digest()
                    prev = blob_rgba_sha256.get(h64)
                    if prev is not None and prev != full_sha:
                        raise RuntimeError(f"Global iconHash64 collision: {format_icon_hash16(h64)}")
                    blob_rgba_sha256[h64] = full_sha
                blob_webp.setdefault(h64, wb)
                frame_map[(norm_path, fidx)] = h64
            for fidx, msg in errs:
                decode_errors.append({"imgPath": norm_path, "frameIndex": fidx, "error": msg})
    else:
        with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as pool:
            futs = [pool.submit(_run_one, j) for j in jobs]
            for fut in concurrent.futures.as_completed(futs):
                npk_name, (norm_path, ver, res, errs) = fut.result()
                hit_npks.add(npk_name)
                vkey = f"V{ver}" if ver >= 0 else "cached"
                version_counts[vkey] = version_counts.get(vkey, 0) + 1
                for fidx, (h64, wb, rgba) in res.items():
                    if rgba is not None:
                        full_sha = hashlib.sha256(rgba).digest()
                        prev = blob_rgba_sha256.get(h64)
                        if prev is not None and prev != full_sha:
                            raise RuntimeError(f"Global iconHash64 collision: {format_icon_hash16(h64)}")
                        blob_rgba_sha256[h64] = full_sha
                    blob_webp.setdefault(h64, wb)
                    frame_map[(norm_path, fidx)] = h64
                for fidx, msg in errs:
                    decode_errors.append({"imgPath": norm_path, "frameIndex": fidx, "error": msg})

    t_extract_end = time.perf_counter()

    pack_info = write_gmicon_pack(
        output_path=output_path,
        frame_map=frame_map,
        blob_webp=blob_webp,
        is_overlay=(mode == "overlay"),
    )
    t_end = time.perf_counter()

    # Build coverage stats if catalog was provided
    coverage: Optional[Dict[str, object]] = None
    if catalog is not None:
        hit_items = 0
        miss_items = 0
        missing_by_path: Dict[str, int] = {}
        missing_samples: List[Dict[str, object]] = []
        for item_id, name, norm_path, fidx in catalog.item_refs:
            if (norm_path, fidx) in frame_map:
                hit_items += 1
            else:
                miss_items += 1
                missing_by_path[norm_path] = missing_by_path.get(norm_path, 0) + 1
                if len(missing_samples) < 30:
                    missing_samples.append({
                        "itemId": item_id,
                        "name": name,
                        "imgPath": norm_path,
                        "frameIndex": fidx,
                    })
        denom = max(1, catalog.items_with_icon)
        coverage = {
            "catalogSource": catalog.source_path,
            "totalItems": catalog.total_items,
            "itemsWithIcon": catalog.items_with_icon,
            "itemsWithoutIcon": catalog.items_without_icon,
            "itemsMatched": hit_items,
            "itemsMissed": miss_items,
            "coverageRate": round(hit_items / denom, 6),
            "coveragePercent": round(100.0 * hit_items / denom, 4),
            "missingPathsCount": len(missing_by_path),
            "missingPathsTop": sorted(missing_by_path.items(), key=lambda x: -x[1])[:25],
            "missingSamples": missing_samples,
        }

    frame_count = int(pack_info["frameCount"])
    blob_count = int(pack_info["blobCount"])
    dedup_ratio = round(1.0 - (blob_count / frame_count), 6) if frame_count > 0 else 0.0

    manifest: Dict[str, object] = {
        "schema": 1,
        "pack": pack_info,
        "dedup": {
            "uniqueFrames": frame_count,
            "uniqueBlobs": blob_count,
            "dedupSavedFrames": max(0, frame_count - blob_count),
            "dedupRatio": dedup_ratio,
            "avgWebPBytes": round(int(pack_info["dataBytes"]) / max(1, blob_count), 2),
        },
        "inputs": {
            "npksScanned": total_npks_scanned,
            "npksRead": len(hit_npks),
            "imgsProcessed": len(jobs),
            "imgVersions": version_counts,
            "packAllMatchedFrames": pack_all_matched_frames,
        },
        "timing": {
            "npkScanSec": round(npk_scan_elapsed, 3),
            "extractEncodeSec": round(t_extract_end - t_extract_start, 3),
            "writePackSec": round(t_end - t_extract_end, 3),
            "totalSec": round(t_end - t_start, 3),
        },
        "collisions": {
            "frameKey64": 0,
            "iconHash64": 0,
        },
        "decodeErrorCount": len(decode_errors),
        "decodeErrorsSample": decode_errors[:30],
    }
    if coverage is not None:
        manifest["coverage"] = coverage

    if manifest_path is not None:
        manifest_path.parent.mkdir(parents=True, exist_ok=True)
        manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return manifest


# ---------------------------------------------------------------------------
# CLI entrypoint
# ---------------------------------------------------------------------------

def _collect_npk_entries(
    image_packs_dir: Optional[Path],
    explicit_npks: Sequence[Path],
    filter_paths: Optional[Set[str]],
    use_default_item_filter: bool,
) -> Tuple[Dict[str, NPKEntry], int]:
    """Scan NPK headers and build norm_img_path -> winning NPKEntry map.

    Precedence: ImagePacks2 files sorted lexicographically by lowercase name,
    followed by any explicit --extra-npk / --npk paths in argument order so
    later patch NPKs cleanly override earlier ones.
    """
    npk_files: List[Path] = []
    if image_packs_dir is not None:
        seen_names: Dict[str, Path] = {}
        for p in image_packs_dir.iterdir():
            if p.is_file() and p.suffix.lower() == ".npk":
                seen_names[p.name.lower()] = p
        npk_files.extend(seen_names[k] for k in sorted(seen_names.keys()))

    for xp in explicit_npks:
        if not xp.is_file():
            raise FileNotFoundError(f"NPK file not found: {xp}")
        npk_files.append(xp)

    entries_by_path: Dict[str, NPKEntry] = {}
    for npk in npk_files:
        for ent in read_npk_directory(npk):
            if filter_paths is not None:
                if ent.norm_path not in filter_paths:
                    continue
            elif use_default_item_filter:
                if not _is_default_item_img(ent.norm_path):
                    continue
            entries_by_path[ent.norm_path] = ent

    return entries_by_path, len(npk_files)


def _load_catalog(args: argparse.Namespace) -> Optional[CatalogStats]:
    if getattr(args, "item_details", None):
        return load_refs_from_item_details(Path(args.item_details))
    if getattr(args, "items_json", None):
        return load_refs_from_items_json(Path(args.items_json))
    return None


def cmd_base(args: argparse.Namespace) -> int:
    tracemalloc.start()
    t0 = time.perf_counter()
    catalog = _load_catalog(args)
    wanted_by_path = catalog.refs_by_path if catalog is not None else None
    filter_paths = set(wanted_by_path.keys()) if wanted_by_path is not None else None

    t_scan0 = time.perf_counter()
    npk_entries, total_npks = _collect_npk_entries(
        image_packs_dir=Path(args.image_packs),
        explicit_npks=[Path(p) for p in (args.extra_npk or [])],
        filter_paths=filter_paths,
        use_default_item_filter=(filter_paths is None),
    )
    npk_scan_elapsed = time.perf_counter() - t_scan0

    manifest = build_pack(
        mode="base",
        npk_entries=npk_entries,
        wanted_by_path=wanted_by_path,
        catalog=catalog,
        output_path=Path(args.output),
        manifest_path=Path(args.manifest) if args.manifest else None,
        workers=args.workers,
        webp_method=args.webp_method,
        cache_dir=Path(args.cache_dir) if args.cache_dir else None,
        pack_all_matched_frames=args.all_matched_frames,
        t_start=t0,
        npk_scan_elapsed=npk_scan_elapsed,
        total_npks_scanned=total_npks,
    )
    _, peak_bytes = tracemalloc.get_traced_memory()
    tracemalloc.stop()
    manifest["peakPythonMemoryMB"] = round(peak_bytes / (1024 * 1024), 2)
    if args.manifest:
        Path(args.manifest).write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(manifest, ensure_ascii=False, indent=2))
    return 0


def cmd_overlay(args: argparse.Namespace) -> int:
    tracemalloc.start()
    t0 = time.perf_counter()
    if not args.npk:
        raise SystemExit("--mode overlay requires at least one --npk <file.NPK>")
    catalog = _load_catalog(args)
    wanted_by_path = catalog.refs_by_path if catalog is not None else None
    filter_paths = set(wanted_by_path.keys()) if (wanted_by_path is not None and not args.all_frames) else None

    t_scan0 = time.perf_counter()
    npk_entries, total_npks = _collect_npk_entries(
        image_packs_dir=None,
        explicit_npks=[Path(p) for p in args.npk],
        filter_paths=filter_paths,
        use_default_item_filter=False,
    )
    npk_scan_elapsed = time.perf_counter() - t_scan0

    manifest = build_pack(
        mode="overlay",
        npk_entries=npk_entries,
        wanted_by_path=wanted_by_path if not args.all_frames else None,
        catalog=catalog,
        output_path=Path(args.output),
        manifest_path=Path(args.manifest) if args.manifest else None,
        workers=args.workers,
        webp_method=args.webp_method,
        cache_dir=Path(args.cache_dir) if args.cache_dir else None,
        pack_all_matched_frames=True if args.all_frames else False,
        t_start=t0,
        npk_scan_elapsed=npk_scan_elapsed,
        total_npks_scanned=total_npks,
    )
    _, peak_bytes = tracemalloc.get_traced_memory()
    tracemalloc.stop()
    manifest["peakPythonMemoryMB"] = round(peak_bytes / (1024 * 1024), 2)
    if args.manifest:
        Path(args.manifest).write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(manifest, ensure_ascii=False, indent=2))
    return 0


def cmd_verify(args: argparse.Namespace) -> int:
    base_reader = GMIconPackReader(Path(args.pack)) if args.pack else None
    overlay_reader = GMIconPackReader(Path(args.overlay)) if args.overlay else None
    if base_reader is None and overlay_reader is None:
        raise SystemExit("--mode verify requires --pack and/or --overlay")

    report: Dict[str, object] = {}
    try:
        if base_reader is not None:
            report["base"] = base_reader.verify_integrity(deep_decode_limit=args.deep_decode)
        if overlay_reader is not None:
            report["overlay"] = overlay_reader.verify_integrity(deep_decode_limit=args.deep_decode)

        store = LayeredIconStore(base=base_reader, overlay=overlay_reader)
        catalog = _load_catalog(args)
        if catalog is not None:
            hits_base = 0
            hits_overlay = 0
            misses = 0
            for _item_id, _name, norm_path, fidx in catalog.item_refs:
                res = store.lookup(norm_path, fidx)
                if res is None:
                    misses += 1
                elif res[0] == "overlay":
                    hits_overlay += 1
                else:
                    hits_base += 1
            denom = max(1, catalog.items_with_icon)
            report["catalogVerify"] = {
                "itemsWithIcon": catalog.items_with_icon,
                "hitsBase": hits_base,
                "hitsOverlay": hits_overlay,
                "misses": misses,
                "coveragePercent": round(100.0 * (hits_base + hits_overlay) / denom, 4),
            }

        if args.export_samples and args.sample_ref:
            out_dir = Path(args.export_samples)
            out_dir.mkdir(parents=True, exist_ok=True)
            exported = []
            for spec in args.sample_ref:
                # Format: label=img_path:frame_idx OR img_path:frame_idx
                if "=" in spec:
                    label, rest = spec.split("=", 1)
                else:
                    label, rest = "", spec
                path_part, idx_s = rest.rsplit(":", 1)
                fidx = int(idx_s)
                res = store.lookup(path_part, fidx)
                if res is None:
                    exported.append({"spec": spec, "found": False})
                    continue
                layer, h64, wb = res
                safe_name = label or f"{Path(path_part).stem}_{fidx}"
                webp_out = out_dir / f"{safe_name}.webp"
                png_out = out_dir / f"{safe_name}.png"
                webp_out.write_bytes(wb)
                with Image.open(io.BytesIO(wb)) as im:
                    im.convert("RGBA").save(png_out, format="PNG")
                exported.append({
                    "spec": spec,
                    "found": True,
                    "layer": layer,
                    "iconHash16": format_icon_hash16(h64),
                    "webpBytes": len(wb),
                    "webpPath": str(webp_out),
                    "pngPath": str(png_out),
                })
            report["exportedSamples"] = exported
    finally:
        if base_reader is not None:
            base_reader.close()
        if overlay_reader is not None:
            overlay_reader.close()

    print(json.dumps(report, ensure_ascii=False, indent=2))
    return 0


def build_arg_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(
        description="Build and verify decoupled dual-layer GMICON01 offline NPK icon packs."
    )
    p.add_argument("--mode", choices=("base", "overlay", "verify"), help="Operation mode: base, overlay, or verify")
    p.add_argument("--verify", action="store_true", help="Shorthand for --mode verify")
    p.add_argument("--image-packs", help="Path to ImagePacks2 directory (--mode base)")
    p.add_argument("--extra-npk", action="append", help="Additional high-priority NPK file(s) (--mode base)")
    p.add_argument("--npk", action="append", help="Incremental NPK file(s) (--mode overlay)")
    p.add_argument("--item-details", help="Optional GMITEM02 item-details-v3-*.bin for scoping & coverage stats")
    p.add_argument("--items-json", help="Optional items.json containing iconPath/iconIndex for scoping & coverage")
    p.add_argument(
        "--all-matched-frames",
        action="store_true",
        help="In --mode base with a catalog, pack ALL frames of matched .img files (future-proof for new PVF items)",
    )
    p.add_argument(
        "--all-frames",
        action="store_true",
        default=True,
        help="In --mode overlay, pack all frames of all .img files inside the supplied --npk files (default: true)",
    )
    p.add_argument("--output", help="Output GMICON01 .bin path (--mode base/overlay)")
    p.add_argument("--manifest", help="Optional output JSON manifest path")
    p.add_argument("--cache-dir", help="Optional incremental frame cache directory")
    p.add_argument("--workers", type=int, default=min(8, max(2, os.cpu_count() or 4)), help="Worker threads for decode/WebP encode")
    p.add_argument("--webp-method", type=int, default=4, choices=range(0, 7), help="WebP lossless compression effort 0..6 (default: 4)")
    # Verify mode args
    p.add_argument("--pack", help="Base GMICON01 .bin path (--mode verify)")
    p.add_argument("--overlay", help="Optional overlay GMICON01 .bin path (--mode verify)")
    p.add_argument("--deep-decode", type=int, default=64, help="Decode up to N WebP blobs with Pillow during verify (0=header only)")
    p.add_argument("--export-samples", help="Directory to export decoded sample icons during --mode verify")
    p.add_argument("--sample-ref", action="append", help="Sample icon ref 'label=img/path.img:frameIdx' to export")
    return p


def main(argv: Optional[Sequence[str]] = None) -> int:
    parser = build_arg_parser()
    args = parser.parse_args(argv)
    mode = "verify" if args.verify else args.mode
    if not mode:
        parser.error("either --mode {base,overlay,verify} or --verify is required")
    if mode == "base":
        if not args.image_packs or not args.output:
            parser.error("--mode base requires --image-packs and --output")
        return cmd_base(args)
    if mode == "overlay":
        if not args.npk or not args.output:
            parser.error("--mode overlay requires --npk and --output")
        return cmd_overlay(args)
    if mode == "verify":
        return cmd_verify(args)
    parser.error(f"Unknown mode: {args.mode}")
    return 2


if __name__ == "__main__":
    sys.exit(main())
