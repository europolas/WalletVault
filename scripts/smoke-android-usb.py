#!/usr/bin/env python3
"""Install the exact signed APK and exercise Android's persisted USB folder path."""
import argparse
import hashlib
import json
import re
import subprocess
import time
import xml.etree.ElementTree as ET
from pathlib import Path


PACKAGE = "lt.walletvault.phone"
ACTIVITY = f"{PACKAGE}/.MainActivity"
TREE = "com.android.externalstorage.documents"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adb", default="adb")
    parser.add_argument("--serial", required=True, help="A disposable Android emulator without personal data")
    parser.add_argument("--baseline", type=Path, help="Install an earlier APK and grant USB access before updating")
    parser.add_argument("--broken", type=Path, help="Optional intermediate APK known to crash while starting USB")
    parser.add_argument("--timeout", type=int, default=180, help="Seconds to wait for Android boot or each screen")
    parser.add_argument("apk", type=Path)
    args = parser.parse_args()
    if not re.fullmatch(r"emulator-[0-9]+", args.serial):
        parser.error("Use a disposable emulator with an explicit emulator serial.")
    if args.broken and not args.baseline:
        parser.error("--broken requires a working --baseline APK.")

    def adb(*command, timeout=100, check=True):
        result = subprocess.run([args.adb, "-s", args.serial, *map(str, command)],
                                capture_output=True, text=True, timeout=timeout, check=check)
        return result.stdout.strip()

    def nodes():
        file = "/data/local/tmp/walletvault-usb-smoke.xml"
        out = adb("shell", "uiautomator", "dump", file, timeout=20, check=False)
        if "dumped to:" not in out.lower():
            return []
        xml = adb("shell", "cat", file, timeout=10)
        return list(ET.fromstring(xml).iter("node"))

    def wait_for(*labels):
        deadline = time.monotonic() + args.timeout
        last = []
        while time.monotonic() < deadline:
            last = nodes()
            for label in labels:
                match = next((node for node in last
                              if label in (node.get("text"), node.get("content-desc"))), None)
                if match is not None:
                    return label, match
            time.sleep(1)
        captions = [node.get("text") for node in last if node.get("text")]
        raise RuntimeError(f"Android did not show {labels}. Last screen: {captions}")

    def tap(node):
        x1, y1, x2, y2 = map(int, re.findall(r"\d+", node.get("bounds", "")))
        adb("shell", "input", "tap", (x1 + x2) // 2, (y1 + y2) // 2)

    def launch():
        adb("shell", "am", "force-stop", PACKAGE)
        adb("shell", "am", "start", "-W", "-n", ACTIVITY)
        return wait_for("Start USB setup")[1]

    def install(apk, update=False):
        flags = ["-r"] if update else []
        result = adb("install", *flags, apk.resolve(), timeout=240)
        if "Success" not in result.splitlines():
            raise RuntimeError(f"Android did not install {apk.name}: {result}")

    def start_usb(expect_existing_grant=False):
        tap(launch())
        if expect_existing_grant:
            wait_for("Waiting for Windows")
        else:
            label, button = wait_for("Waiting for Windows", "Choose folder")
            if label == "Choose folder":
                tap(button)
                label, button = wait_for("Use this folder", "USE THIS FOLDER")
                if button.get("enabled") != "true":
                    tap(wait_for("WalletVault")[1])
                    label, button = wait_for("Use this folder", "USE THIS FOLDER")
                if button.get("enabled") != "true":
                    raise RuntimeError("The Android folder picker did not enable the folder grant.")
                tap(button)
                label, button = wait_for("Allow", "ALLOW", "Waiting for Windows")
                if label != "Waiting for Windows":
                    tap(button)
                wait_for("Waiting for Windows")
        wait_for("Stop process")
        if not adb("shell", "pidof", PACKAGE, timeout=10):
            raise RuntimeError("The Android phone process stopped.")
        deadline = time.monotonic() + args.timeout
        while time.monotonic() < deadline:
            ready = adb("shell", "cat", "/sdcard/Download/WalletVault/WalletVault.ready", timeout=10, check=False)
            try:
                status = json.loads(ready)
            except json.JSONDecodeError:
                status = {}
            if status.get("protocol") == "WalletVault/USBReady/1" and status.get("state") == "waiting":
                break
            time.sleep(1)
        else:
            raise RuntimeError("The USB mailbox did not publish its waiting heartbeat.")
        tap(wait_for("Stop process")[1])
        wait_for("Start USB setup")

    installed = False
    try:
        deadline = time.monotonic() + args.timeout
        while time.monotonic() < deadline:
            if adb("shell", "getprop", "sys.boot_completed", timeout=10, check=False) == "1":
                break
            time.sleep(2)
        else:
            raise RuntimeError("The Android emulator did not finish booting.")
        adb("shell", "input", "keyevent", "82")
        if adb("shell", "pm", "path", PACKAGE, check=False):
            raise RuntimeError("The emulator already contains WalletVault. Use an empty disposable emulator.")
        if args.baseline:
            install(args.baseline)
            installed = True
            start_usb()
        if args.broken:
            install(args.broken, update=True)
            button = launch()
            adb("logcat", "-b", "crash", "-c")
            tap(button)
            deadline = time.monotonic() + args.timeout
            while time.monotonic() < deadline:
                crash = adb("logcat", "-b", "crash", "-d", timeout=10)
                if "NoClassDefFoundError" in crash and any(
                    name in crash for name in (f"{PACKAGE}.UsbMailbox", "Llt/walletvault/phone/UsbMailbox;")
                ):
                    break
                time.sleep(1)
            else:
                raise RuntimeError("The known UsbMailbox crash did not reproduce.")
        install(args.apk, update=bool(args.baseline))
        installed = True
        start_usb(expect_existing_grant=bool(args.baseline))
        # A second launch covers the stored-grant path even on a fresh install.
        start_usb(expect_existing_grant=True)
        print(json.dumps({
            "apk_sha256": hashlib.sha256(args.apk.read_bytes()).hexdigest(),
            "api_level": adb("shell", "getprop", "ro.build.version.sdk"),
            "start_usb_and_waiting_heartbeat": "pass",
            "in_place_update_preserved_usb_grant": bool(args.baseline),
            "previous_crash_reproduced": bool(args.broken),
        }))
    finally:
        if installed:
            adb("shell", "am", "force-stop", PACKAGE, timeout=10, check=False)
            adb("shell", "rm", "-f", "/data/local/tmp/walletvault-usb-smoke.xml", timeout=10, check=False)


if __name__ == "__main__":
    main()
