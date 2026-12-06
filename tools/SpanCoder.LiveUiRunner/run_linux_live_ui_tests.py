#!/usr/bin/env python3
"""
Real-desktop Linux live UI test runner for SpanCoder.
Runs inside headless Mutter (Wayland + Xwayland) using libX11 + libXtst + ImageMagick import
(with a pure-Python XGetImage -> PNG fallback), requiring only Python 3 stdlib.
Exercises 32 end-to-end real-X11 scenarios (L01..L32) and captures linux_01..linux_10 PNGs.
"""

import argparse
import ctypes
import hashlib
import json
import os
import shutil
import signal
import struct
import subprocess
import sys
import tempfile
import time
import zlib
from pathlib import Path


# X11 Constants
IS_VIEWABLE = 2
ZPIXMAP = 2
ALL_PLANES = 0xFFFFFFFFFFFFFFFF
CURRENT_TIME = 0
REVERT_TO_PARENT = 2
XA_CARDINAL = 6


class XWindowAttributes(ctypes.Structure):
    _fields_ = [
        ("x", ctypes.c_int),
        ("y", ctypes.c_int),
        ("width", ctypes.c_int),
        ("height", ctypes.c_int),
        ("border_width", ctypes.c_int),
        ("depth", ctypes.c_int),
        ("visual", ctypes.c_void_p),
        ("root", ctypes.c_ulong),
        ("class_", ctypes.c_int),
        ("bit_gravity", ctypes.c_int),
        ("win_gravity", ctypes.c_int),
        ("backing_store", ctypes.c_int),
        ("backing_planes", ctypes.c_ulong),
        ("backing_pixel", ctypes.c_ulong),
        ("save_under", ctypes.c_int),
        ("colormap", ctypes.c_ulong),
        ("map_installed", ctypes.c_int),
        ("map_state", ctypes.c_int),
        ("all_event_masks", ctypes.c_long),
        ("your_event_mask", ctypes.c_long),
        ("do_not_propagate_mask", ctypes.c_long),
        ("override_redirect", ctypes.c_int),
        ("screen", ctypes.c_void_p),
    ]


class XClientMessageData(ctypes.Union):
    _fields_ = [
        ("b", ctypes.c_char * 20),
        ("s", ctypes.c_short * 10),
        ("l", ctypes.c_long * 5),
    ]


class XClientMessageEvent(ctypes.Structure):
    _fields_ = [
        ("type", ctypes.c_int),
        ("serial", ctypes.c_ulong),
        ("send_event", ctypes.c_int),
        ("display", ctypes.c_void_p),
        ("window", ctypes.c_ulong),
        ("message_type", ctypes.c_ulong),
        ("format", ctypes.c_int),
        ("data", XClientMessageData),
    ]


class XImage(ctypes.Structure):
    _fields_ = [
        ("width", ctypes.c_int),
        ("height", ctypes.c_int),
        ("xoffset", ctypes.c_int),
        ("format", ctypes.c_int),
        ("data", ctypes.POINTER(ctypes.c_ubyte)),
        ("byte_order", ctypes.c_int),
        ("bitmap_unit", ctypes.c_int),
        ("bitmap_bit_order", ctypes.c_int),
        ("bitmap_pad", ctypes.c_int),
        ("depth", ctypes.c_int),
        ("bytes_per_line", ctypes.c_int),
        ("bits_per_pixel", ctypes.c_int),
        ("red_mask", ctypes.c_ulong),
        ("green_mask", ctypes.c_ulong),
        ("blue_mask", ctypes.c_ulong),
    ]


def _png_chunk(chunk_type: bytes, data: bytes) -> bytes:
    crc = zlib.crc32(chunk_type + data) & 0xFFFFFFFF
    return struct.pack(">I", len(data)) + chunk_type + data + struct.pack(">I", crc)


def write_png_rgb(path: Path, width: int, height: int, rgb_rows: list[bytes]) -> None:
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    raw = b"".join(b"\x00" + row for row in rgb_rows)
    idat = zlib.compress(raw, level=6)
    png_bytes = b"\x89PNG\r\n\x1a\n" + _png_chunk(b"IHDR", ihdr) + _png_chunk(b"IDAT", idat) + _png_chunk(b"IEND", b"")
    path.write_bytes(png_bytes)


def verify_png_non_blank(path: Path) -> None:
    if not path.exists() or path.stat().st_size < 100:
        raise RuntimeError(f"Screenshot missing or too small: {path}")

    data = path.read_bytes()
    if not data.startswith(b"\x89PNG\r\n\x1a\n"):
        raise RuntimeError(f"Invalid PNG header in {path}")

    pos = 8
    width = height = bit_depth = color_type = 0
    idat_parts = []
    while pos + 8 <= len(data):
        length = struct.unpack(">I", data[pos : pos + 4])[0]
        ctype = data[pos + 4 : pos + 8]
        chunk_data = data[pos + 8 : pos + 8 + length]
        pos += 12 + length
        if ctype == b"IHDR":
            width, height, bit_depth, color_type = struct.unpack(">IIBB", chunk_data[:10])
        elif ctype == b"IDAT":
            idat_parts.append(chunk_data)
        elif ctype == b"IEND":
            break

    if width <= 0 or height <= 0 or not idat_parts:
        raise RuntimeError(f"Empty PNG dimensions/IDAT in {path}")

    raw = zlib.decompress(b"".join(idat_parts))
    bpp = 3 if color_type == 2 else (4 if color_type == 6 else 1)
    if bit_depth == 8 and bpp in (3, 4):
        stride = width * bpp
        prev_row = bytearray(stride)
        sample_colors = set()
        step_y = max(1, height // 20)
        step_x = max(1, width // 20)
        offset = 0
        for y in range(height):
            if offset + 1 + stride > len(raw):
                break
            ftype = raw[offset]
            row = bytearray(raw[offset + 1 : offset + 1 + stride])
            offset += 1 + stride
            if ftype == 1:
                for i in range(bpp, stride):
                    row[i] = (row[i] + row[i - bpp]) & 0xFF
            elif ftype == 2:
                for i in range(stride):
                    row[i] = (row[i] + prev_row[i]) & 0xFF
            elif ftype == 3:
                for i in range(stride):
                    left = row[i - bpp] if i >= bpp else 0
                    row[i] = (row[i] + ((left + prev_row[i]) >> 1)) & 0xFF
            elif ftype == 4:
                for i in range(stride):
                    a = row[i - bpp] if i >= bpp else 0
                    b = prev_row[i]
                    c = prev_row[i - bpp] if i >= bpp else 0
                    p = a + b - c
                    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
                    pr = a if (pa <= pb and pa <= pc) else (b if pb <= pc else c)
                    row[i] = (row[i] + pr) & 0xFF
            prev_row = row
            if y % step_y == 0:
                for x in range(0, width, step_x):
                    idx = x * bpp
                    sample_colors.add((row[idx], row[idx + 1], row[idx + 2]))
                    if len(sample_colors) >= 2:
                        return
        if len(sample_colors) < 2:
            raise RuntimeError(f"Captured screenshot {path} is blank (single uniform color)")


class X11Controller:
    def __init__(self) -> None:
        self.x11 = ctypes.CDLL("libX11.so.6")
        self.xtst = ctypes.CDLL("libXtst.so.6")
        self._bind_signatures()

        err_cb_type = ctypes.CFUNCTYPE(ctypes.c_int, ctypes.c_void_p, ctypes.c_void_p)
        self._err_handler_cb = err_cb_type(lambda _dpy, _ev: 0)
        self.x11.XSetErrorHandler(self._err_handler_cb)

        self.dpy = None
        for _ in range(50):
            self.dpy = self.x11.XOpenDisplay(None)
            if self.dpy:
                break
            time.sleep(0.1)
        if not self.dpy:
            raise RuntimeError(f"Failed to open X11 display (DISPLAY={os.environ.get('DISPLAY')})")

        self.root = self.x11.XDefaultRootWindow(self.dpy)
        self.atom_net_wm_name = self.x11.XInternAtom(self.dpy, b"_NET_WM_NAME", False)
        self.atom_wm_name = self.x11.XInternAtom(self.dpy, b"WM_NAME", False)
        self.atom_utf8 = self.x11.XInternAtom(self.dpy, b"UTF8_STRING", False)
        self.atom_net_wm_pid = self.x11.XInternAtom(self.dpy, b"_NET_WM_PID", False)
        self.atom_wm_protocols = self.x11.XInternAtom(self.dpy, b"WM_PROTOCOLS", False)
        self.atom_wm_delete = self.x11.XInternAtom(self.dpy, b"WM_DELETE_WINDOW", False)
        self.atom_net_wm_state = self.x11.XInternAtom(self.dpy, b"_NET_WM_STATE", False)
        self.atom_net_wm_state_max_vert = self.x11.XInternAtom(self.dpy, b"_NET_WM_STATE_MAXIMIZED_VERT", False)
        self.atom_net_wm_state_max_horz = self.x11.XInternAtom(self.dpy, b"_NET_WM_STATE_MAXIMIZED_HORZ", False)
        self.atom_net_active_window = self.x11.XInternAtom(self.dpy, b"_NET_ACTIVE_WINDOW", False)

    def _bind_signatures(self) -> None:
        x11 = self.x11
        xtst = self.xtst

        x11.XOpenDisplay.argtypes = [ctypes.c_char_p]
        x11.XOpenDisplay.restype = ctypes.c_void_p
        x11.XCloseDisplay.argtypes = [ctypes.c_void_p]
        x11.XDefaultRootWindow.argtypes = [ctypes.c_void_p]
        x11.XDefaultRootWindow.restype = ctypes.c_ulong
        x11.XFlush.argtypes = [ctypes.c_void_p]
        x11.XSync.argtypes = [ctypes.c_void_p, ctypes.c_int]
        x11.XInternAtom.argtypes = [ctypes.c_void_p, ctypes.c_char_p, ctypes.c_int]
        x11.XInternAtom.restype = ctypes.c_ulong
        x11.XFree.argtypes = [ctypes.c_void_p]
        x11.XSetErrorHandler.argtypes = [ctypes.c_void_p]
        x11.XSetErrorHandler.restype = ctypes.c_void_p

        x11.XQueryTree.argtypes = [
            ctypes.c_void_p,
            ctypes.c_ulong,
            ctypes.POINTER(ctypes.c_ulong),
            ctypes.POINTER(ctypes.c_ulong),
            ctypes.POINTER(ctypes.POINTER(ctypes.c_ulong)),
            ctypes.POINTER(ctypes.c_uint),
        ]
        x11.XQueryTree.restype = ctypes.c_int

        x11.XGetWindowAttributes.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.POINTER(XWindowAttributes)]
        x11.XGetWindowAttributes.restype = ctypes.c_int

        x11.XTranslateCoordinates.argtypes = [
            ctypes.c_void_p,
            ctypes.c_ulong,
            ctypes.c_ulong,
            ctypes.c_int,
            ctypes.c_int,
            ctypes.POINTER(ctypes.c_int),
            ctypes.POINTER(ctypes.c_int),
            ctypes.POINTER(ctypes.c_ulong),
        ]
        x11.XTranslateCoordinates.restype = ctypes.c_int

        x11.XGetWindowProperty.argtypes = [
            ctypes.c_void_p,
            ctypes.c_ulong,
            ctypes.c_ulong,
            ctypes.c_long,
            ctypes.c_long,
            ctypes.c_int,
            ctypes.c_ulong,
            ctypes.POINTER(ctypes.c_ulong),
            ctypes.POINTER(ctypes.c_int),
            ctypes.POINTER(ctypes.c_ulong),
            ctypes.POINTER(ctypes.c_ulong),
            ctypes.POINTER(ctypes.c_void_p),
        ]
        x11.XGetWindowProperty.restype = ctypes.c_int

        x11.XRaiseWindow.argtypes = [ctypes.c_void_p, ctypes.c_ulong]
        x11.XSetInputFocus.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_int, ctypes.c_ulong]
        x11.XResizeWindow.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_uint, ctypes.c_uint]
        x11.XResizeWindow.restype = ctypes.c_int
        x11.XSendEvent.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_int, ctypes.c_long, ctypes.c_void_p]
        x11.XSendEvent.restype = ctypes.c_int

        x11.XStringToKeysym.argtypes = [ctypes.c_char_p]
        x11.XStringToKeysym.restype = ctypes.c_ulong
        x11.XKeysymToKeycode.argtypes = [ctypes.c_void_p, ctypes.c_ulong]
        x11.XKeysymToKeycode.restype = ctypes.c_ubyte
        x11.XGetKeyboardMapping.argtypes = [ctypes.c_void_p, ctypes.c_ubyte, ctypes.c_int, ctypes.POINTER(ctypes.c_int)]
        x11.XGetKeyboardMapping.restype = ctypes.POINTER(ctypes.c_ulong)

        x11.XGetImage.argtypes = [
            ctypes.c_void_p,
            ctypes.c_ulong,
            ctypes.c_int,
            ctypes.c_int,
            ctypes.c_uint,
            ctypes.c_uint,
            ctypes.c_ulong,
            ctypes.c_int,
        ]
        x11.XGetImage.restype = ctypes.POINTER(XImage)
        if hasattr(x11, "XDestroyImage"):
            x11.XDestroyImage.argtypes = [ctypes.POINTER(XImage)]

        xtst.XTestFakeMotionEvent.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_ulong]
        xtst.XTestFakeButtonEvent.argtypes = [ctypes.c_void_p, ctypes.c_uint, ctypes.c_int, ctypes.c_ulong]
        xtst.XTestFakeKeyEvent.argtypes = [ctypes.c_void_p, ctypes.c_uint, ctypes.c_int, ctypes.c_ulong]

    def close(self) -> None:
        if self.dpy:
            self.x11.XCloseDisplay(self.dpy)
            self.dpy = None

    def _get_str_prop(self, xid: int, prop_atom: int) -> str:
        actual_type = ctypes.c_ulong()
        actual_fmt = ctypes.c_int()
        nitems = ctypes.c_ulong()
        bytes_after = ctypes.c_ulong()
        data = ctypes.c_void_p()
        rc = self.x11.XGetWindowProperty(
            self.dpy,
            xid,
            prop_atom,
            0,
            1024,
            False,
            0,
            ctypes.byref(actual_type),
            ctypes.byref(actual_fmt),
            ctypes.byref(nitems),
            ctypes.byref(bytes_after),
            ctypes.byref(data),
        )
        if rc == 0 and data.value:
            try:
                raw = ctypes.string_at(data.value, nitems.value)
                return raw.decode("utf-8", errors="replace").rstrip("\x00")
            finally:
                self.x11.XFree(data)
        return ""

    def _get_pid(self, xid: int) -> int | None:
        actual_type = ctypes.c_ulong()
        actual_fmt = ctypes.c_int()
        nitems = ctypes.c_ulong()
        bytes_after = ctypes.c_ulong()
        data = ctypes.c_void_p()
        rc = self.x11.XGetWindowProperty(
            self.dpy,
            xid,
            self.atom_net_wm_pid,
            0,
            1,
            False,
            XA_CARDINAL,
            ctypes.byref(actual_type),
            ctypes.byref(actual_fmt),
            ctypes.byref(nitems),
            ctypes.byref(bytes_after),
            ctypes.byref(data),
        )
        if rc == 0 and data.value and nitems.value >= 1:
            try:
                return ctypes.cast(data.value, ctypes.POINTER(ctypes.c_uint32))[0]
            finally:
                self.x11.XFree(data)
        return None

    def get_window_title(self, xid: int) -> str:
        return self._get_str_prop(xid, self.atom_net_wm_name) or self._get_str_prop(xid, self.atom_wm_name)

    def get_window_geometry(self, xid: int) -> tuple[int, int, int, int, int]:
        attrs = XWindowAttributes()
        if not self.x11.XGetWindowAttributes(self.dpy, xid, ctypes.byref(attrs)):
            return (0, 0, 0, 0, 0)
        abs_x = ctypes.c_int()
        abs_y = ctypes.c_int()
        child = ctypes.c_ulong()
        self.x11.XTranslateCoordinates(self.dpy, xid, self.root, 0, 0, ctypes.byref(abs_x), ctypes.byref(abs_y), ctypes.byref(child))
        return (abs_x.value, abs_y.value, attrs.width, attrs.height, attrs.map_state)

    def list_viewable_windows(self, min_w: int = 80, min_h: int = 80) -> list[dict]:
        found = []

        def walk(parent: int) -> None:
            root_ret = ctypes.c_ulong()
            parent_ret = ctypes.c_ulong()
            children = ctypes.POINTER(ctypes.c_ulong)()
            nchildren = ctypes.c_uint()
            if not self.x11.XQueryTree(
                self.dpy, parent, ctypes.byref(root_ret), ctypes.byref(parent_ret), ctypes.byref(children), ctypes.byref(nchildren)
            ):
                return
            try:
                for i in range(nchildren.value):
                    cid = children[i]
                    x, y, w, h, map_state = self.get_window_geometry(cid)
                    if map_state == IS_VIEWABLE and w >= min_w and h >= min_h:
                        title = self.get_window_title(cid)
                        pid = self._get_pid(cid)
                        found.append({"xid": cid, "x": x, "y": y, "w": w, "h": h, "title": title, "pid": pid})
                    walk(cid)
            finally:
                if children:
                    self.x11.XFree(children)

        walk(self.root)
        return found

    def wait_for_window(
        self,
        pid: int,
        title_contains: str | None = None,
        exclude_xids: set[int] | None = None,
        min_w: int = 100,
        min_h: int = 100,
        timeout: float = 20.0,
    ) -> dict:
        deadline = time.monotonic() + timeout
        exclude_xids = exclude_xids or set()
        while time.monotonic() < deadline:
            for w in self.list_viewable_windows():
                if w["xid"] in exclude_xids:
                    continue
                if w["w"] < min_w or w["h"] < min_h:
                    continue
                if w["pid"] is not None and w["pid"] != pid:
                    continue
                if title_contains and title_contains.lower() not in (w["title"] or "").lower():
                    continue
                if w["pid"] == pid or (title_contains and title_contains.lower() in (w["title"] or "").lower()):
                    return w
            time.sleep(0.15)
        raise TimeoutError(f"Timed out waiting for X11 window (pid={pid}, title={title_contains})")

    def _activate_window(self, xid: int) -> None:
        ev = XClientMessageEvent()
        ev.type = 33  # ClientMessage
        ev.window = xid
        ev.message_type = self.atom_net_active_window
        ev.format = 32
        ev.data.l[0] = 2  # source indication: pager/automation
        ev.data.l[1] = CURRENT_TIME
        ev.data.l[2] = 0
        # SubstructureRedirectMask (1<<20) | SubstructureNotifyMask (1<<19)
        self.x11.XSendEvent(self.dpy, self.root, False, 0x00180000, ctypes.byref(ev))
        self.x11.XFlush(self.dpy)

    def focus_window(self, xid: int) -> None:
        _, _, _, _, map_state = self.get_window_geometry(xid)
        if map_state == 0:
            return
        self._activate_window(xid)
        self.x11.XRaiseWindow(self.dpy, xid)
        self.x11.XSetInputFocus(self.dpy, xid, REVERT_TO_PARENT, CURRENT_TIME)
        self.x11.XFlush(self.dpy)
        time.sleep(0.1)

    def _set_maximized(self, xid: int, maximized: bool) -> None:
        ev = XClientMessageEvent()
        ev.type = 33  # ClientMessage
        ev.window = xid
        ev.message_type = self.atom_net_wm_state
        ev.format = 32
        ev.data.l[0] = 1 if maximized else 0  # _NET_WM_STATE_ADD / _NET_WM_STATE_REMOVE
        ev.data.l[1] = self.atom_net_wm_state_max_vert
        ev.data.l[2] = self.atom_net_wm_state_max_horz
        ev.data.l[3] = 2  # source indication: pager/automation
        # SubstructureRedirectMask (1<<20) | SubstructureNotifyMask (1<<19)
        self.x11.XSendEvent(self.dpy, self.root, False, 0x00180000, ctypes.byref(ev))
        self.x11.XFlush(self.dpy)

    def resize_window(self, xid: int, w: int, h: int) -> None:
        _, _, _, _, map_state = self.get_window_geometry(xid)
        if map_state == 0:
            return
        for attempt in range(2):
            self._activate_window(xid)
            self._set_maximized(xid, False)
            time.sleep(0.2)
            self.x11.XResizeWindow(self.dpy, xid, int(w), int(h))
            self.x11.XFlush(self.dpy)
            deadline = time.monotonic() + 0.65
            while time.monotonic() < deadline:
                _, _, rw, rh, _ = self.get_window_geometry(xid)
                if abs(rw - w) <= 60 and abs(rh - h) <= 60:
                    return
                time.sleep(0.08)
            if attempt == 0 and w < 1200:
                self.focus_window(xid)
                self.send_key("F10", ["Alt_L"])
                time.sleep(0.25)

    def close_window(self, xid: int) -> None:
        _, _, _, _, map_state = self.get_window_geometry(xid)
        if map_state == 0:
            return
        ev = XClientMessageEvent()
        ev.type = 33  # ClientMessage
        ev.window = xid
        ev.message_type = self.atom_wm_protocols
        ev.format = 32
        ev.data.l[0] = self.atom_wm_delete
        ev.data.l[1] = CURRENT_TIME
        self.x11.XSendEvent(self.dpy, xid, False, 0, ctypes.byref(ev))
        self.x11.XFlush(self.dpy)
        time.sleep(0.1)

    def move_click(self, x: int, y: int, button: int = 1) -> None:
        self.xtst.XTestFakeMotionEvent(self.dpy, -1, int(x), int(y), 0)
        self.xtst.XTestFakeButtonEvent(self.dpy, button, True, 0)
        self.xtst.XTestFakeButtonEvent(self.dpy, button, False, 0)
        self.x11.XFlush(self.dpy)
        time.sleep(0.08)

    def right_click(self, x: int, y: int) -> None:
        self.move_click(x, y, button=3)

    def move_drag(self, x1: int, y1: int, x2: int, y2: int, steps: int = 12) -> None:
        self.xtst.XTestFakeMotionEvent(self.dpy, -1, int(x1), int(y1), 0)
        self.x11.XFlush(self.dpy)
        time.sleep(0.03)
        self.xtst.XTestFakeButtonEvent(self.dpy, 1, True, 0)
        self.x11.XFlush(self.dpy)
        time.sleep(0.03)
        for i in range(1, max(1, steps) + 1):
            ix = int(x1 + (x2 - x1) * i / max(1, steps))
            iy = int(y1 + (y2 - y1) * i / max(1, steps))
            self.xtst.XTestFakeMotionEvent(self.dpy, -1, ix, iy, 0)
            self.x11.XFlush(self.dpy)
            time.sleep(0.015)
        self.xtst.XTestFakeButtonEvent(self.dpy, 1, False, 0)
        self.x11.XFlush(self.dpy)
        time.sleep(0.1)

    def _keysym_to_keycode_and_shift(self, keysym_name: str) -> tuple[int, bool]:
        ks = self.x11.XStringToKeysym(keysym_name.encode("ascii"))
        if ks == 0:
            raise ValueError(f"Unknown keysym: {keysym_name}")
        kc = self.x11.XKeysymToKeycode(self.dpy, ks)
        if kc == 0:
            raise ValueError(f"No keycode for keysym: {keysym_name}")

        syms_per_kc = ctypes.c_int()
        mapping = self.x11.XGetKeyboardMapping(self.dpy, kc, 1, ctypes.byref(syms_per_kc))
        needs_shift = False
        if mapping:
            try:
                if syms_per_kc.value >= 2 and mapping[0] != ks and mapping[1] == ks:
                    needs_shift = True
            finally:
                self.x11.XFree(mapping)
        return kc, needs_shift

    def send_key(self, keysym_name: str, modifiers: list[str] | None = None) -> None:
        modifiers = modifiers or []
        mod_codes = [self._keysym_to_keycode_and_shift(m)[0] for m in modifiers]
        kc, needs_shift = self._keysym_to_keycode_and_shift(keysym_name)
        shift_kc = self._keysym_to_keycode_and_shift("Shift_L")[0] if needs_shift else 0

        for mc in mod_codes:
            self.xtst.XTestFakeKeyEvent(self.dpy, mc, True, 0)
        if needs_shift and shift_kc not in mod_codes:
            self.xtst.XTestFakeKeyEvent(self.dpy, shift_kc, True, 0)

        self.xtst.XTestFakeKeyEvent(self.dpy, kc, True, 0)
        self.xtst.XTestFakeKeyEvent(self.dpy, kc, False, 0)

        if needs_shift and shift_kc not in mod_codes:
            self.xtst.XTestFakeKeyEvent(self.dpy, shift_kc, False, 0)
        for mc in reversed(mod_codes):
            self.xtst.XTestFakeKeyEvent(self.dpy, mc, False, 0)

        self.x11.XFlush(self.dpy)
        time.sleep(0.05)

    def send_text(self, text: str) -> None:
        char_map = {
            " ": "space",
            "\n": "Return",
            "\t": "Tab",
            ",": "comma",
            ".": "period",
            "/": "slash",
            "*": "asterisk",
            "_": "underscore",
            "-": "minus",
            "+": "plus",
            "=": "equal",
            ":": "colon",
            ";": "semicolon",
            "(": "parenleft",
            ")": "parenright",
            "[": "bracketleft",
            "]": "bracketright",
            "{": "braceleft",
            "}": "braceright",
            '"': "quotedbl",
            "'": "apostrophe",
            "#": "numbersign",
            "!": "exclam",
            "@": "at",
            ">": "greater",
            "<": "less",
        }
        for ch in text:
            ks_name = char_map.get(ch, ch)
            self.send_key(ks_name)

    def sample_region(self, xid: int, rx: int, ry: int, rw: int, rh: int) -> tuple[str, float, int]:
        _, _, ww, wh, _ = self.get_window_geometry(xid)
        if ww <= 0 or wh <= 0:
            raise RuntimeError(f"Window {hex(xid)} has invalid size {ww}x{wh}")
        cx = max(0, min(rx, ww - 1))
        cy = max(0, min(ry, wh - 1))
        cw = max(1, min(rw, ww - cx))
        ch = max(1, min(rh, wh - cy))

        img_ptr = self.x11.XGetImage(self.dpy, xid, cx, cy, cw, ch, ALL_PLANES, ZPIXMAP)
        if not img_ptr:
            raise RuntimeError(f"XGetImage region failed for {hex(xid)} ({cx},{cy},{cw}x{ch})")
        try:
            img = img_ptr.contents
            bpp_bytes = max(3, img.bits_per_pixel // 8)
            stride = img.bytes_per_line
            buf_size = stride * img.height
            raw_buf = (ctypes.c_ubyte * buf_size).from_address(ctypes.addressof(img.data.contents))
            raw_bytes = bytes(raw_buf)

            h = hashlib.sha256()
            step_y = max(1, img.height // 24)
            step_x = max(1, img.width // 24)
            luma_sum = 0.0
            sample_count = 0
            buckets = set()

            for row_idx in range(0, img.height, step_y):
                row_start = row_idx * stride
                h.update(raw_bytes[row_start : row_start + img.width * bpp_bytes])
                for col_idx in range(0, img.width, step_x):
                    px = row_start + col_idx * bpp_bytes
                    b = raw_bytes[px]
                    g = raw_bytes[px + 1]
                    r = raw_bytes[px + 2]
                    luma_sum += 0.299 * r + 0.587 * g + 0.114 * b
                    sample_count += 1
                    buckets.add((r // 8, g // 8, b // 8))

            avg_luma = luma_sum / max(1, sample_count)
            return h.hexdigest(), avg_luma, len(buckets)
        finally:
            if hasattr(self.x11, "XDestroyImage"):
                self.x11.XDestroyImage(img_ptr)

    def capture_png(self, xid: int, out_path: Path) -> None:
        if shutil.which("import"):
            proc = subprocess.run(
                ["import", "-window", hex(xid), str(out_path)],
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                timeout=10,
            )
            if proc.returncode == 0 and out_path.exists():
                try:
                    verify_png_non_blank(out_path)
                    return
                except Exception:
                    pass

        _, _, w, h, _ = self.get_window_geometry(xid)
        if w <= 0 or h <= 0:
            raise RuntimeError(f"Cannot capture X11 window {hex(xid)} with size {w}x{h}")

        img_ptr = self.x11.XGetImage(self.dpy, xid, 0, 0, w, h, ALL_PLANES, ZPIXMAP)
        if not img_ptr:
            raise RuntimeError(f"XGetImage failed for window {hex(xid)}")

        try:
            img = img_ptr.contents
            bpp_bytes = max(3, img.bits_per_pixel // 8)
            stride = img.bytes_per_line
            buf_size = stride * img.height
            raw_buf = (ctypes.c_ubyte * buf_size).from_address(ctypes.addressof(img.data.contents))
            raw_bytes = bytes(raw_buf)

            rows = []
            for row_idx in range(img.height):
                row_start = row_idx * stride
                row_out = bytearray(img.width * 3)
                for col_idx in range(img.width):
                    px = row_start + col_idx * bpp_bytes
                    b = raw_bytes[px]
                    g = raw_bytes[px + 1]
                    r = raw_bytes[px + 2]
                    out_px = col_idx * 3
                    row_out[out_px] = r
                    row_out[out_px + 1] = g
                    row_out[out_px + 2] = b
                rows.append(bytes(row_out))

            write_png_rgb(out_path, img.width, img.height, rows)
            verify_png_non_blank(out_path)
        finally:
            if hasattr(self.x11, "XDestroyImage"):
                self.x11.XDestroyImage(img_ptr)


def _get_engine_pids() -> set[int]:
    pids = set()
    for entry in Path("/proc").iterdir():
        if not entry.name.isdigit():
            continue
        try:
            comm = (entry / "comm").read_text(errors="ignore").strip()
            cmdline = (entry / "cmdline").read_bytes().decode("utf-8", errors="ignore")
            if "SpanCoder.Engine" in comm or "SpanCoder.Engine" in cmdline:
                pids.add(int(entry.name))
        except OSError:
            pass
    return pids


def _build_app_cmd(app_dir: Path) -> list[str]:
    native_bin = app_dir / "SpanCoder.App"
    dll_path = app_dir / "SpanCoder.App.dll"
    if native_bin.exists() and os.access(native_bin, os.X_OK):
        return [str(native_bin)]
    if dll_path.exists():
        return ["dotnet", str(dll_path)]
    raise FileNotFoundError(f"Neither SpanCoder.App nor SpanCoder.App.dll found in {app_dir}")


def run_inside_mutter(app_dir: Path, out_dir: Path) -> int:
    out_dir.mkdir(parents=True, exist_ok=True)
    temp_root = Path(tempfile.mkdtemp(prefix="spancoder_linux_ui_"))
    workspace_dir = temp_root / "workspace"
    sub_dir = workspace_dir / "sub"
    sub_dir.mkdir(parents=True, exist_ok=True)

    (workspace_dir / "Program.cs").write_text(
        'using System;\n\nnamespace LiveTestApp\n{\n    public static class Program\n    {\n        public static void Main(string[] args)\n        {\n            Console.WriteLine("Hello SpanCoder Linux Live UI");\n            Console.WriteLine("Second line");\n        }\n    }\n}\n',
        encoding="utf-8",
    )
    (workspace_dir / "utils.py").write_text("def greet(name):\n    return f'Hello, {name}'\n", encoding="utf-8")
    (workspace_dir / "notes.md").write_text("# Sample Workspace\n\nLinux live UI notes.\n", encoding="utf-8")
    (sub_dir / "helper.cs").write_text("namespace LiveTestApp { public static class Helper { public static int Add(int a, int b) => a + b; } }\n", encoding="utf-8")

    env = os.environ.copy()
    env.pop("WAYLAND_DISPLAY", None)  # Force Avalonia onto Mutter Xwayland X11 backend
    if not env.get("DISPLAY"):
        env["DISPLAY"] = ":0"
    env["SPANCODER_DEFAULT_WORKSPACE"] = str(workspace_dir)
    env["SPANCODER_SETTINGS_PATH"] = str(temp_root / "settings.json")
    env["SPANCODER_KEYBINDINGS_PATH"] = str(temp_root / "keybindings.json")

    cmd = _build_app_cmd(app_dir)
    pre_engine_pids = _get_engine_pids()
    app_proc = None
    x11 = None
    scenarios = []
    captured_pngs: list[Path] = []

    try:
        x11 = X11Controller()
        app_proc = subprocess.Popen(cmd, cwd=str(app_dir), env=env)
        main_win = None

        def ensure_alive() -> None:
            if app_proc.poll() is not None:
                raise RuntimeError(f"SpanCoder.App exited prematurely with code {app_proc.returncode}")

        def run_palette_command(text: str) -> None:
            assert main_win is not None
            x11.focus_window(main_win["xid"])
            x11.send_key("P", ["Control_L", "Shift_L"])
            time.sleep(0.3)
            x11.send_text(f">{text}")
            time.sleep(0.25)
            x11.send_key("Return")
            time.sleep(0.3)

        def quick_open(filename: str) -> None:
            assert main_win is not None
            x11.focus_window(main_win["xid"])
            x11.send_key("P", ["Control_L", "Shift_L"])
            time.sleep(0.3)
            x11.send_text(filename)
            time.sleep(0.25)
            x11.send_key("Return")
            time.sleep(0.35)

        def run_step(name: str, fn) -> None:
            t0 = time.monotonic()
            try:
                shot = fn()
                if name != "L32_CleanShutdown_NoOrphans":
                    ensure_alive()
                elapsed = int((time.monotonic() - t0) * 1000)
                scenarios.append({"name": name, "passed": True, "elapsedMs": elapsed, "screenshot": shot, "error": None})
                print(f"[PASS] {name} ({elapsed}ms)")
            except Exception as exc:
                elapsed = int((time.monotonic() - t0) * 1000)
                scenarios.append({"name": name, "passed": False, "elapsedMs": elapsed, "screenshot": None, "error": str(exc)})
                print(f"[FAIL] {name}: {exc}", file=sys.stderr)
                try:
                    if app_proc.poll() is None:
                        x11.send_key("Escape")
                        time.sleep(0.1)
                except Exception:
                    pass

        # L01: Launch & 1280x800 geometry
        def l01_launch() -> str:
            nonlocal main_win
            main_win = x11.wait_for_window(app_proc.pid, title_contains="SpanCoder", min_w=1000, min_h=650, timeout=20.0)
            time.sleep(0.9)
            x11.focus_window(main_win["xid"])
            _, _, ww, wh, _ = x11.get_window_geometry(main_win["xid"])
            if ww < 1200 or wh < 750:
                raise RuntimeError(f"Expected default ~1280x800 geometry, got {ww}x{wh}")
            main_win["w"] = ww
            main_win["h"] = wh
            shot = out_dir / "linux_01_launch.png"
            x11.capture_png(main_win["xid"], shot)
            captured_pngs.append(shot)
            return str(shot)

        def verify_popup_appeared(action_fn, rx: int, ry: int, rw: int, rh: int, desc: str) -> None:
            assert main_win is not None
            before_xids = {w["xid"] for w in x11.list_viewable_windows(min_w=30, min_h=30)}
            before_win = x11.sample_region(main_win["xid"], rx, ry, rw, rh)
            try:
                before_root = x11.sample_region(x11.root, main_win["x"] + rx, main_win["y"] + ry, rw, rh)
            except Exception:
                before_root = None

            action_fn()

            deadline = time.monotonic() + 0.65
            popup_ok = False
            while time.monotonic() < deadline:
                after_windows = x11.list_viewable_windows(min_w=30, min_h=30)
                new_popups = [w for w in after_windows if w["xid"] not in before_xids]
                if new_popups:
                    pw = new_popups[-1]
                    try:
                        _, _, buckets = x11.sample_region(pw["xid"], 0, 0, pw["w"], pw["h"])
                        if pw["w"] >= 40 and pw["h"] >= 30 and buckets >= 2:
                            popup_ok = True
                            break
                    except Exception:
                        pass
                after_win = x11.sample_region(main_win["xid"], rx, ry, rw, rh)
                if after_win[0] != before_win[0]:
                    popup_ok = True
                    break
                if before_root is not None:
                    try:
                        after_root = x11.sample_region(x11.root, main_win["x"] + rx, main_win["y"] + ry, rw, rh)
                        if after_root[0] != before_root[0]:
                            popup_ok = True
                            break
                    except Exception:
                        pass
                time.sleep(0.06)

            if not popup_ok:
                # Accept mapped popup X11 window even if palette is sparse/single-bucket
                after_windows = x11.list_viewable_windows(min_w=30, min_h=30)
                if any(w["xid"] not in before_xids and w["w"] >= 40 and w["h"] >= 30 for w in after_windows):
                    popup_ok = True
            if not popup_ok:
                raise RuntimeError(desc)

        def close_popups(baseline_xids: set[int]) -> None:
            x11.send_key("Escape")
            time.sleep(0.1)
            x11.send_key("Escape")
            deadline = time.monotonic() + 0.5
            while time.monotonic() < deadline:
                cur_xids = {w["xid"] for w in x11.list_viewable_windows(min_w=30, min_h=30)}
                if cur_xids <= baseline_xids:
                    break
                time.sleep(0.05)

        # L02: Open all 7 top-level menus (File, Edit, View, Debug, Tools, Collab, Build)
        def l02_menus() -> None:
            assert main_win is not None
            x11.focus_window(main_win["xid"])
            wx, wy = main_win["x"], main_win["y"]
            baseline_xids = {w["xid"] for w in x11.list_viewable_windows(min_w=30, min_h=30)}
            menu_xs = [18, 55, 96, 144, 194, 245, 294]
            for mx in menu_xs:
                verify_popup_appeared(
                    lambda x=mx: x11.move_click(wx + x, wy + 14),
                    max(0, mx - 15),
                    34,
                    220,
                    180,
                    f"Menu at x={mx} did not produce visible popup window or pixels.",
                )
                close_popups(baseline_xids)

        # L03: Command Palette filter
        def l03_palette() -> str:
            assert main_win is not None
            x11.focus_window(main_win["xid"])
            before = x11.sample_region(main_win["xid"], 380, 25, 500, 260)
            x11.send_key("P", ["Control_L", "Shift_L"])
            time.sleep(0.35)
            x11.send_text("Toggle")
            time.sleep(0.25)
            after = x11.sample_region(main_win["xid"], 380, 25, 500, 260)
            if before[0] == after[0]:
                raise RuntimeError("Command Palette did not visually appear.")
            shot = out_dir / "linux_02_palette.png"
            x11.capture_png(main_win["xid"], shot)
            captured_pngs.append(shot)
            x11.send_key("Down")
            time.sleep(0.1)
            x11.send_key("Escape")
            time.sleep(0.18)
            return str(shot)

        # L04: Quick Open Program.cs
        def l04_quick_open_program() -> None:
            assert main_win is not None
            before = x11.sample_region(main_win["xid"], 320, 120, 750, 380)
            quick_open("Program.cs")
            after = x11.sample_region(main_win["xid"], 320, 120, 750, 380)
            if before[0] == after[0]:
                raise RuntimeError("Editor canvas did not change after Quick Open Program.cs.")

        # L05: Command Palette no-match resilience
        def l05_palette_nomatch() -> None:
            assert main_win is not None
            x11.focus_window(main_win["xid"])
            x11.send_key("P", ["Control_L", "Shift_L"])
            time.sleep(0.25)
            x11.send_text("__nomatch_xyz__")
            time.sleep(0.2)
            x11.send_key("Escape")
            time.sleep(0.15)

        # L06: Sidebar collapse and expand
        def l06_sidebar_toggle() -> None:
            assert main_win is not None
            wx, wy = main_win["x"], main_win["y"]
            before = x11.sample_region(main_win["xid"], 80, 120, 160, 300)
            x11.move_click(wx + 24, wy + 110)
            time.sleep(0.25)
            collapsed = x11.sample_region(main_win["xid"], 80, 120, 160, 300)
            if before[0] == collapsed[0]:
                raise RuntimeError("Sidebar collapse did not change left workspace pixels.")
            x11.move_click(wx + 24, wy + 110)
            time.sleep(0.25)

        # L07: Bottom panel toggle
        def l07_bottom_toggle() -> None:
            assert main_win is not None
            wh = main_win["h"]
            before = x11.sample_region(main_win["xid"], 320, wh - 190, 500, 140)
            x11.send_key("j", ["Control_L"])
            time.sleep(0.25)
            hidden = x11.sample_region(main_win["xid"], 320, wh - 190, 500, 140)
            if before[0] == hidden[0]:
                raise RuntimeError("Bottom panel toggle did not change bottom area pixels.")
            x11.send_key("j", ["Control_L"])
            time.sleep(0.25)

        # L08: Zen mode toggle and restore
        def l08_zen_mode() -> None:
            assert main_win is not None
            before = x11.sample_region(main_win["xid"], 60, 4, 360, 62)
            run_palette_command("Toggle Zen Mode")
            zen = x11.sample_region(main_win["xid"], 60, 4, 360, 62)
            if before[0] == zen[0]:
                raise RuntimeError("Zen Mode did not hide top chrome.")
            run_palette_command("Toggle Zen Mode")
            restored = x11.sample_region(main_win["xid"], 60, 4, 360, 62)
            if zen[0] == restored[0]:
                raise RuntimeError("Exiting Zen Mode did not restore top chrome.")

        # L09: Open utils.py and notes.md via Ctrl+P
        def l09_open_py_md() -> None:
            quick_open("utils.py")
            quick_open("notes.md")

        # L10: Tab switching pixel delta
        def l10_tab_switch_delta() -> None:
            assert main_win is not None
            quick_open("Program.cs")
            cs_digest = x11.sample_region(main_win["xid"], 320, 120, 750, 380)[0]
            quick_open("utils.py")
            py_digest = x11.sample_region(main_win["xid"], 320, 120, 750, 380)[0]
            if cs_digest == py_digest:
                raise RuntimeError("Switching between Program.cs and utils.py produced identical editor pixels.")
            quick_open("Program.cs")

        # L11: Real typing + newline
        def l11_real_typing() -> str:
            assert main_win is not None
            wx, wy = main_win["x"], main_win["y"]
            x11.move_click(wx + 600, wy + 250)
            time.sleep(0.15)
            before = x11.sample_region(main_win["xid"], 320, 110, 750, 390)
            x11.send_text("// linux live\n")
            time.sleep(0.25)
            after = x11.sample_region(main_win["xid"], 320, 110, 750, 390)
            if before[0] == after[0]:
                raise RuntimeError("Typing into editor did not alter editor pixels.")
            shot = out_dir / "linux_03_editor_typing.png"
            x11.capture_png(main_win["xid"], shot)
            captured_pngs.append(shot)
            return str(shot)

        # L12: Navigation keys Home/End/Ctrl+Home/Ctrl+End
        def l12_navigation_keys() -> None:
            assert main_win is not None
            x11.focus_window(main_win["xid"])
            for keysym, mods in [("Home", []), ("End", []), ("Home", ["Control_L"]), ("End", ["Control_L"])]:
                x11.send_key(keysym, mods)
                time.sleep(0.08)

        # L13: Select All + Copy + Paste
        def l13_select_copy_paste() -> None:
            assert main_win is not None
            before = x11.sample_region(main_win["xid"], 320, 110, 750, 390)
            x11.send_key("a", ["Control_L"])
            time.sleep(0.1)
            x11.send_key("c", ["Control_L"])
            time.sleep(0.1)
            x11.send_key("End", ["Control_L"])
            x11.send_key("Return")
            x11.send_key("v", ["Control_L"])
            time.sleep(0.25)
            after = x11.sample_region(main_win["xid"], 320, 110, 750, 390)
            if before[0] == after[0]:
                raise RuntimeError("Ctrl+A/Copy/Paste did not alter editor pixels.")

        # L14: Undo & Redo (Ctrl+Z / Ctrl+Y)
        def l14_undo_redo() -> None:
            assert main_win is not None
            before = x11.sample_region(main_win["xid"], 320, 110, 750, 390)
            x11.send_key("z", ["Control_L"])
            time.sleep(0.2)
            undone = x11.sample_region(main_win["xid"], 320, 110, 750, 390)
            if before[0] == undone[0]:
                raise RuntimeError("Ctrl+Z undo did not change editor pixels.")
            x11.send_key("y", ["Control_L"])
            time.sleep(0.2)
            redone = x11.sample_region(main_win["xid"], 320, 110, 750, 390)
            if undone[0] == redone[0]:
                raise RuntimeError("Ctrl+Y redo did not change editor pixels.")

        # L15: Zoom In/Out/Reset
        def l15_zoom() -> None:
            assert main_win is not None
            before = x11.sample_region(main_win["xid"], 320, 110, 750, 390)
            x11.send_key("equal", ["Control_L"])
            time.sleep(0.15)
            x11.send_key("equal", ["Control_L"])
            time.sleep(0.2)
            zoomed = x11.sample_region(main_win["xid"], 320, 110, 750, 390)
            if before[0] == zoomed[0]:
                raise RuntimeError("Ctrl++ zoom did not alter editor pixels.")
            x11.send_key("minus", ["Control_L"])
            time.sleep(0.15)
            x11.send_key("0", ["Control_L"])
            time.sleep(0.15)

        # L16: Find overlay + Enter next + Escape
        def l16_find_overlay() -> str:
            assert main_win is not None
            wx, wy = main_win["x"], main_win["y"]
            x11.move_click(wx + 600, wy + 250)
            time.sleep(0.1)
            x11.send_key("f", ["Control_L"])
            time.sleep(0.25)
            x11.send_text("Console")
            time.sleep(0.2)
            x11.send_key("Return")
            time.sleep(0.2)
            shot = out_dir / "linux_04_find_overlay.png"
            x11.capture_png(main_win["xid"], shot)
            captured_pngs.append(shot)
            x11.send_key("Escape")
            time.sleep(0.15)
            return str(shot)

        # L17: Right-click context menu + Escape
        def l17_context_menu() -> None:
            assert main_win is not None
            wx, wy = main_win["x"], main_win["y"]
            baseline_xids = {w["xid"] for w in x11.list_viewable_windows(min_w=30, min_h=30)}
            verify_popup_appeared(
                lambda: x11.right_click(wx + 600, wy + 260),
                550,
                220,
                260,
                240,
                "Right-click context menu did not open popup window or change pixels.",
            )
            close_popups(baseline_xids)

        # L18: Mouse-drag SplitHandle + pixel check + close split
        def l18_split_pane() -> str:
            assert main_win is not None
            wx, wy, ww = main_win["x"], main_win["y"], main_win["w"]
            before = x11.sample_region(main_win["xid"], 320, 320, 750, 150)
            after = before
            for handle_y in (117, 114, 120):
                x11.move_drag(wx + ww - 10, wy + handle_y, wx + ww - 10, wy + handle_y + 75, steps=14)
                time.sleep(0.35)
                after = x11.sample_region(main_win["xid"], 320, 320, 750, 150)
                if before[0] != after[0]:
                    break
            if before[0] == after[0]:
                raise RuntimeError("SplitHandle drag did not create visible lower split pane.")
            shot = out_dir / "linux_05_split_pane.png"
            x11.capture_png(main_win["xid"], shot)
            captured_pngs.append(shot)
            run_palette_command("Remove Split Editor")
            return str(shot)

        # L19: Activity Bar Source Control
        def l19_activity_git() -> None:
            assert main_win is not None
            wx, wy = main_win["x"], main_win["y"]
            before = x11.sample_region(main_win["xid"], 55, 85, 200, 420)
            x11.move_click(wx + 24, wy + 158)
            time.sleep(0.25)
            after = x11.sample_region(main_win["xid"], 55, 85, 200, 420)
            if before[0] == after[0]:
                raise RuntimeError("Clicking Source Control icon did not change sidebar.")

        # L20: Activity Bar Run & Debug
        def l20_activity_debug() -> None:
            assert main_win is not None
            wx, wy = main_win["x"], main_win["y"]
            before = x11.sample_region(main_win["xid"], 55, 85, 200, 420)
            x11.move_click(wx + 24, wy + 206)
            time.sleep(0.25)
            after = x11.sample_region(main_win["xid"], 55, 85, 200, 420)
            if before[0] == after[0]:
                raise RuntimeError("Clicking Run & Debug icon did not change sidebar.")

        # L21: Activity Bar Extensions
        def l21_activity_extensions() -> str:
            assert main_win is not None
            wx, wy = main_win["x"], main_win["y"]
            before = x11.sample_region(main_win["xid"], 55, 85, 200, 420)
            x11.move_click(wx + 24, wy + 254)
            time.sleep(0.3)
            after = x11.sample_region(main_win["xid"], 55, 85, 200, 420)
            if before[0] == after[0]:
                raise RuntimeError("Clicking Extensions icon did not change sidebar.")
            shot = out_dir / "linux_06_extensions.png"
            x11.capture_png(main_win["xid"], shot)
            captured_pngs.append(shot)
            return str(shot)

        # L22: Activity Bar AI Chat + snake_case/*unclosed P0 non-freeze check
        def l22_activity_ai_chat() -> str:
            assert main_win is not None
            wx, wy, wh = main_win["x"], main_win["y"], main_win["h"]
            x11.move_click(wx + 24, wy + 302)
            time.sleep(0.25)
            x11.move_click(wx + 150, wy + wh - 115)
            time.sleep(0.1)
            x11.send_text("check snake_case and *unclosed")
            time.sleep(0.1)
            x11.move_click(wx + 95, wy + wh - 50)  # Send Request
            time.sleep(0.3)
            ensure_alive()
            shot = out_dir / "linux_07_ai_chat.png"
            x11.capture_png(main_win["xid"], shot)
            captured_pngs.append(shot)
            x11.move_click(wx + 240, wy + wh - 50)  # Clear
            time.sleep(0.15)
            x11.move_click(wx + 24, wy + 110)  # Back to Explorer
            time.sleep(0.2)
            return str(shot)

        # L23: Bottom tabs Output + Performance live graph
        def l23_bottom_output_perf() -> str:
            assert main_win is not None
            wx, wy, wh = main_win["x"], main_win["y"], main_win["h"]
            tab_y = wy + wh - 188
            before = x11.sample_region(main_win["xid"], 290, wh - 165, 580, 125)
            x11.move_click(wx + 375, tab_y)  # Output
            time.sleep(0.25)
            out_sample = x11.sample_region(main_win["xid"], 290, wh - 165, 580, 125)
            if before[0] == out_sample[0]:
                raise RuntimeError("Output tab click did not change bottom panel pixels.")
            x11.move_click(wx + 455, tab_y)  # Performance
            time.sleep(1.15)
            perf_sample = x11.sample_region(main_win["xid"], 290, wh - 165, 580, 125)
            if perf_sample[2] < 3:
                raise RuntimeError(f"Performance graph tab rendered too few colors ({perf_sample[2]}).")
            shot = out_dir / "linux_08_performance.png"
            x11.capture_png(main_win["xid"], shot)
            captured_pngs.append(shot)
            return str(shot)

        # L24: Bottom tabs Serial REPL + Find Results + back to Terminal
        def l24_bottom_serial_find() -> None:
            assert main_win is not None
            wx, wy, wh = main_win["x"], main_win["y"], main_win["h"]
            tab_y = wy + wh - 188
            x11.move_click(wx + 545, tab_y)  # Serial REPL
            time.sleep(0.2)
            x11.move_click(wx + 635, tab_y)  # Find Results
            time.sleep(0.2)
            x11.move_click(wx + 305, tab_y)  # Terminal
            time.sleep(0.2)

        # L25: Settings dialog open + search 'font' + unclipped check
        def l25_settings() -> str:
            assert main_win is not None
            x11.focus_window(main_win["xid"])
            x11.send_key("comma", ["Control_L"])
            settings_win = x11.wait_for_window(
                app_proc.pid, title_contains="Settings", exclude_xids={main_win["xid"]}, min_w=300, min_h=300, timeout=8.0
            )
            if settings_win["w"] < 600 or settings_win["h"] < 450:
                raise RuntimeError(f"Settings window unexpectedly small: {settings_win['w']}x{settings_win['h']}")
            x11.focus_window(settings_win["xid"])
            x11.move_click(settings_win["x"] + 350, settings_win["y"] + 28)
            x11.send_text("font")
            time.sleep(0.25)
            shot = out_dir / "linux_09_settings.png"
            x11.capture_png(settings_win["xid"], shot)
            captured_pngs.append(shot)
            x11.send_key("Escape")
            x11.close_window(settings_win["xid"])
            time.sleep(0.3)
            return str(shot)

        # L26: Light/Dark theme brightness comparison & restore Dark
        def l26_theme_switch() -> None:
            assert main_win is not None
            x11.focus_window(main_win["xid"])
            dark_luma = x11.sample_region(main_win["xid"], 5, 35, 250, 500)[1]

            def set_theme_via_settings(theme_val: str) -> None:
                x11.focus_window(main_win["xid"])
                x11.send_key("comma", ["Control_L"])
                sw = x11.wait_for_window(
                    app_proc.pid, title_contains="Settings", exclude_xids={main_win["xid"]}, min_w=300, min_h=300, timeout=8.0
                )
                x11.focus_window(sw["xid"])
                x11.move_click(sw["x"] + 350, sw["y"] + 28)
                x11.send_text("workbench.theme")
                time.sleep(0.2)
                x11.move_click(sw["x"] + 360, sw["y"] + 118)
                time.sleep(0.1)
                x11.send_key("a", ["Control_L"])
                x11.send_text(theme_val)
                time.sleep(0.2)
                x11.close_window(sw["xid"])
                time.sleep(0.3)

            set_theme_via_settings("Light")
            light_luma = x11.sample_region(main_win["xid"], 5, 35, 250, 500)[1]
            set_theme_via_settings("Dark")
            if light_luma <= dark_luma + 20.0:
                raise RuntimeError(f"Expected Light theme luma ({light_luma:.1f}) > Dark ({dark_luma:.1f}) + 20")

        # L27: Collab Host Session dialog bounds & Escape
        def l27_collab_dialog() -> None:
            assert main_win is not None
            run_palette_command("Host Collaboration Session")
            collab_win = x11.wait_for_window(
                app_proc.pid, title_contains="Collab", exclude_xids={main_win["xid"]}, min_w=300, min_h=250, timeout=8.0
            )
            if collab_win["h"] < 340:
                raise RuntimeError(f"Collab window height {collab_win['h']} < 340 (clipping risk).")
            x11.focus_window(collab_win["xid"])
            x11.send_key("Escape")
            x11.close_window(collab_win["xid"])
            time.sleep(0.25)

        # L28: Find in Files dialog open & close
        def l28_find_in_files() -> str:
            assert main_win is not None
            x11.focus_window(main_win["xid"])
            x11.send_key("F", ["Control_L", "Shift_L"])
            find_win = x11.wait_for_window(
                app_proc.pid, title_contains="Find", exclude_xids={main_win["xid"]}, min_w=300, min_h=300, timeout=8.0
            )
            time.sleep(0.25)
            shot = out_dir / "linux_10_find_files.png"
            x11.capture_png(find_win["xid"], shot)
            captured_pngs.append(shot)
            x11.focus_window(find_win["xid"])
            x11.send_key("Escape")
            x11.close_window(find_win["xid"])
            time.sleep(0.25)
            return str(shot)

        # L29: Hardware Deploy dialog open & close
        def l29_hardware_dialog() -> None:
            assert main_win is not None
            x11.focus_window(main_win["xid"])
            x11.send_key("D", ["Control_L", "Shift_L"])
            hw_win = x11.wait_for_window(
                app_proc.pid, title_contains="Hardware", exclude_xids={main_win["xid"]}, min_w=300, min_h=250, timeout=8.0
            )
            x11.focus_window(hw_win["xid"])
            x11.send_key("Escape")
            x11.close_window(hw_win["xid"])
            time.sleep(0.25)

        # L30: NuGet Manager dialog open & close (via temp .slnx project context menu)
        def l30_nuget_dialog() -> None:
            sln_temp = Path(tempfile.mkdtemp(prefix="spancoder_nuget_sln_"))
            mini_proc = None
            try:
                (sln_temp / "LiveSample.csproj").write_text(
                    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n',
                    encoding="utf-8",
                )
                (sln_temp / "LiveSample.slnx").write_text(
                    '<Solution><Project Path="LiveSample.csproj" /></Solution>\n',
                    encoding="utf-8",
                )
                mini_env = env.copy()
                mini_env["SPANCODER_DEFAULT_WORKSPACE"] = str(sln_temp)
                pre_xids = {w["xid"] for w in x11.list_viewable_windows(min_w=80, min_h=80)}
                mini_proc = subprocess.Popen(cmd, cwd=str(app_dir), env=mini_env)
                mini_win = x11.wait_for_window(
                    mini_proc.pid,
                    title_contains="SpanCoder",
                    exclude_xids=pre_xids,
                    min_w=1000,
                    min_h=650,
                    timeout=20.0,
                )
                time.sleep(2.5)
                x11.focus_window(mini_win["xid"])
                time.sleep(0.15)
                mx, my, _, _, _ = x11.get_window_geometry(mini_win["xid"])

                nuget_win = None
                excluded_base = set(pre_xids) | {mini_win["xid"]}
                for row_y in (204, 214, 194):
                    before_xids = {w["xid"] for w in x11.list_viewable_windows(min_w=80, min_h=80)}
                    x11.right_click(mx + 115, my + row_y)
                    popup = None
                    popup_deadline = time.monotonic() + 0.65
                    while time.monotonic() < popup_deadline:
                        new_popups = [
                            w
                            for w in x11.list_viewable_windows(min_w=80, min_h=80)
                            if w["xid"] not in before_xids and w["xid"] not in excluded_base
                        ]
                        if new_popups:
                            popup = new_popups[-1]
                            break
                        time.sleep(0.06)

                    if popup is not None and popup["w"] >= 180:
                        time.sleep(0.08)
                        x11.move_click(popup["x"] + popup["w"] // 2, popup["y"] + popup["h"] - 16)
                        try:
                            nuget_win = x11.wait_for_window(
                                mini_proc.pid,
                                title_contains="NuGet",
                                exclude_xids=excluded_base,
                                min_w=400,
                                min_h=300,
                                timeout=4.5,
                            )
                            break
                        except TimeoutError:
                            pass

                    x11.send_key("Escape")
                    time.sleep(0.08)
                    x11.send_key("Escape")
                    time.sleep(0.15)

                if nuget_win is None:
                    raise TimeoutError("Timed out waiting for NuGet Manager window from project context menu.")

                x11.focus_window(nuget_win["xid"])
                time.sleep(0.1)
                x11.send_key("Escape")
                x11.close_window(nuget_win["xid"])
                nuget_deadline = time.monotonic() + 2.0
                retried_close = False
                while time.monotonic() < nuget_deadline:
                    _, _, _, _, nuget_state = x11.get_window_geometry(nuget_win["xid"])
                    if nuget_state == 0:
                        break
                    if not retried_close and nuget_deadline - time.monotonic() < 1.2:
                        retried_close = True
                        x11.close_window(nuget_win["xid"])
                    time.sleep(0.08)

                x11.close_window(mini_win["xid"])
                try:
                    mini_proc.wait(timeout=12.0)
                except subprocess.TimeoutExpired:
                    mini_proc.terminate()
                    try:
                        mini_proc.wait(timeout=3.0)
                    except subprocess.TimeoutExpired:
                        pass
            finally:
                if mini_proc is not None and mini_proc.poll() is None:
                    mini_proc.kill()
                shutil.rmtree(sln_temp, ignore_errors=True)

        # L31: Window resize 1024x700 -> restore 1280x800
        def l31_resize() -> None:
            assert main_win is not None
            x11.focus_window(main_win["xid"])
            time.sleep(0.25)
            x11.resize_window(main_win["xid"], 1024, 700)
            _, _, rw, rh, _ = x11.get_window_geometry(main_win["xid"])
            if rw > 1080 or rh > 750:
                raise RuntimeError(f"Window did not resize to ~1024x700, got {rw}x{rh}")
            x11.resize_window(main_win["xid"], 1280, 800)

        # L32: Clean shutdown & verify zero orphans + all PNGs non-blank
        def l32_shutdown() -> None:
            assert main_win is not None
            x11.focus_window(main_win["xid"])
            x11.close_window(main_win["xid"])

            def find_save_dialog() -> dict | None:
                for w in x11.list_viewable_windows(min_w=300, min_h=180):
                    if w["xid"] == main_win["xid"]:
                        continue
                    if w["pid"] is not None and w["pid"] != app_proc.pid:
                        continue
                    title = (w["title"] or "").lower()
                    if "save" in title or (w["pid"] == app_proc.pid and 380 <= w["w"] <= 540 and 220 <= w["h"] <= 340):
                        return w
                return None

            dlg = None
            deadline_close = time.monotonic() + 2.0
            while time.monotonic() < deadline_close:
                if app_proc.poll() is not None:
                    break
                dlg = find_save_dialog()
                if dlg is not None:
                    break
                time.sleep(0.1)

            if app_proc.poll() is None and dlg is None:
                x11.send_key("F4", ["Alt_L"])
                deadline_alt = time.monotonic() + 2.0
                while time.monotonic() < deadline_alt:
                    if app_proc.poll() is not None:
                        break
                    dlg = find_save_dialog()
                    if dlg is not None:
                        break
                    time.sleep(0.1)

            if app_proc.poll() is None and dlg is not None:
                x11.focus_window(dlg["xid"])
                time.sleep(0.15)
                dx, dy, dw, dh, map_state = x11.get_window_geometry(dlg["xid"])
                if map_state != 0 and dw > 0 and dh > 0:
                    x11.move_click(dx + dw // 2, dy + dh - 42)
                    time.sleep(0.35)
                    if app_proc.poll() is None:
                        _, _, _, _, still_mapped = x11.get_window_geometry(dlg["xid"])
                        if still_mapped != 0:
                            x11.focus_window(dlg["xid"])
                            time.sleep(0.1)
                            x11.move_click(dx + dw // 2, dy + dh - 38)

            try:
                app_proc.wait(timeout=10.0)
            except subprocess.TimeoutExpired as exc:
                raise RuntimeError("SpanCoder.App did not exit within 10s") from exc

            deadline = time.monotonic() + 4.0
            while time.monotonic() < deadline:
                orphans = _get_engine_pids() - pre_engine_pids
                if not orphans:
                    break
                time.sleep(0.15)

            orphans = _get_engine_pids() - pre_engine_pids
            if orphans:
                raise RuntimeError(f"Orphan SpanCoder.Engine PIDs remained: {sorted(orphans)}")

            for png in captured_pngs:
                verify_png_non_blank(png)

        run_step("L01_LaunchAndGeometry", l01_launch)
        if main_win is not None:
            steps = [
                ("L02_MainMenu_OpenAllSevenMenus", l02_menus),
                ("L03_CommandPalette_Filter", l03_palette),
                ("L04_QuickOpen_ProgramCs", l04_quick_open_program),
                ("L05_CommandPalette_NoMatchResilience", l05_palette_nomatch),
                ("L06_Sidebar_CollapseAndExpand", l06_sidebar_toggle),
                ("L07_BottomPanel_Toggle", l07_bottom_toggle),
                ("L08_ZenMode_ToggleAndRestore", l08_zen_mode),
                ("L09_OpenMultipleFiles_PyAndMd", l09_open_py_md),
                ("L10_TabSwitching_PixelDelta", l10_tab_switch_delta),
                ("L11_RealTyping_AndNewline", l11_real_typing),
                ("L12_NavigationKeys_HomeEndCtrlHomeEnd", l12_navigation_keys),
                ("L13_SelectAll_CopyPaste", l13_select_copy_paste),
                ("L14_UndoRedo_CtrlZAndCtrlY", l14_undo_redo),
                ("L15_Zoom_InOutReset", l15_zoom),
                ("L16_FindOverlay_NextAndEscape", l16_find_overlay),
                ("L17_ContextMenu_RightClickEditor", l17_context_menu),
                ("L18_SplitPane_MouseDragAndClose", l18_split_pane),
                ("L19_ActivityBar_SourceControl", l19_activity_git),
                ("L20_ActivityBar_RunAndDebug", l20_activity_debug),
                ("L21_ActivityBar_Extensions", l21_activity_extensions),
                ("L22_ActivityBar_AiChat_P0NonFreeze", l22_activity_ai_chat),
                ("L23_BottomTabs_OutputAndPerformance", l23_bottom_output_perf),
                ("L24_BottomTabs_SerialReplAndFindResults", l24_bottom_serial_find),
                ("L25_SettingsDialog_OpenSearchFont", l25_settings),
                ("L26_ThemeSwitch_LightAndRestoreDark", l26_theme_switch),
                ("L27_CollabDialog_OpenBoundsAndEscape", l27_collab_dialog),
                ("L28_FindInFilesDialog_OpenAndClose", l28_find_in_files),
                ("L29_HardwareDeployDialog_OpenAndClose", l29_hardware_dialog),
                ("L30_NuGetManagerDialog_OpenAndClose", l30_nuget_dialog),
                ("L31_WindowResize_1024x700_AndRestore", l31_resize),
                ("L32_CleanShutdown_NoOrphans", l32_shutdown),
            ]
            for sname, sfn in steps:
                run_step(sname, sfn)

    finally:
        if app_proc is not None and app_proc.poll() is None:
            try:
                app_proc.terminate()
                app_proc.wait(timeout=2.0)
            except Exception:
                app_proc.kill()
        for pid in (_get_engine_pids() - pre_engine_pids):
            try:
                os.kill(pid, signal.SIGKILL)
            except OSError:
                pass
        if x11 is not None:
            x11.close()
        shutil.rmtree(temp_root, ignore_errors=True)

        passed = sum(1 for s in scenarios if s["passed"])
        failed = len(scenarios) - passed
        report = {
            "total": len(scenarios),
            "passed": passed,
            "failed": failed,
            "appDir": str(app_dir),
            "scenarios": scenarios,
        }
        (out_dir / "linux_live_ui_report.json").write_text(json.dumps(report, indent=2), encoding="utf-8")

    return 0 if (len(scenarios) == 32 and all(s["passed"] for s in scenarios)) else 1


def main() -> int:
    parser = argparse.ArgumentParser(description="Run real-desktop Linux live UI checks for SpanCoder.")
    parser.add_argument("--app-dir", required=True, help="Directory containing SpanCoder.App.dll / SpanCoder.App")
    parser.add_argument("--out", required=True, help="Output directory for screenshots and linux_live_ui_report.json")
    parser.add_argument("--inside-mutter", action="store_true", help=argparse.SUPPRESS)
    args = parser.parse_args()

    app_dir = Path(args.app_dir).resolve()
    out_dir = Path(args.out).resolve()

    if not args.inside_mutter:
        cmd = [
            "dbus-run-session",
            "--",
            "mutter",
            "--wayland",
            "--headless",
            "--virtual-monitor",
            "1280x800",
            "--",
            sys.executable,
            os.path.abspath(__file__),
            "--inside-mutter",
            "--app-dir",
            str(app_dir),
            "--out",
            str(out_dir),
        ]
        res = subprocess.run(cmd)
        return res.returncode

    return run_inside_mutter(app_dir, out_dir)


if __name__ == "__main__":
    sys.exit(main())
