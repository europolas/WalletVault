#!/usr/bin/env python3
"""Build ARM64 Android candidates; publisher releases require an explicit signer."""
from pathlib import Path
import argparse, os, subprocess, shutil, tempfile
parser=argparse.ArgumentParser(description=__doc__)
parser.add_argument('--variant',choices=['debug','validation','release'],default='debug',help='debug preserves the existing development signing identity; release requires WV_ANDROID_RELEASE_* credentials')
args=parser.parse_args()
root=Path(__file__).resolve().parents[1]
os.chdir(root)
env=dict(os.environ)
if args.variant=='release':
    names=['KEYSTORE','STORE_PASSWORD','KEY_ALIAS','KEY_PASSWORD','CERT_SHA256']
    if any(not env.get('WV_ANDROID_RELEASE_'+name,'').strip() for name in names):
        raise SystemExit('Publisher release signing is not configured. Supply the WV_ANDROID_RELEASE_* credentials and pinned certificate fingerprint; no debug signer fallback is permitted.')
sdk=Path(env.get('ANDROID_HOME',env.get('ANDROID_SDK_ROOT','')))
ndk=Path(env.get('ANDROID_NDK_HOME',str(sdk/'ndk/27.2.12479018')))
compiler=ndk/'toolchains/llvm/prebuilt/linux-x86_64/bin'
if not (compiler/'aarch64-linux-android30-clang').exists():raise SystemExit('Install Android NDK 27.2.12479018 and set ANDROID_HOME.')
gradle = ['apps/android/gradlew', '-p', 'apps/android', '--no-daemon', '--max-workers=1',
          '--no-build-cache', '-Pkotlin.incremental=false']
# A previous development APK had unresolved DEX classes after an incremental build.
# Clean both Kotlin and D8 outputs before building the tested, publishable artifact.
subprocess.run([*gradle, ':app:clean'], env=env, check=True)
env['CARGO_TARGET_AARCH64_LINUX_ANDROID_LINKER']=str(compiler/'aarch64-linux-android30-clang')
env['CC_aarch64_linux_android']=str(compiler/'aarch64-linux-android30-clang')
env['AR_aarch64_linux_android']=str(compiler/'llvm-ar')
subprocess.run(['cargo','build','--locked','-p','wv-phone-bridge','--features','bindgen'],env=env,check=True)
subprocess.run(['cargo','run','--locked','-p','wv-phone-bridge','--features','bindgen','--bin','wv-bindgen','--','generate','--library','target/debug/libwv_phone_bridge.so','--language','kotlin','--config','crates/wv-phone-bridge/bindgen-config.toml','--no-format','--out-dir','apps/android/app/src/main/java'],env=env,check=True)
# Align the ARM64 bridge for devices with 16 KiB memory pages as well as 4 KiB.
subprocess.run(['cargo', 'rustc', '--locked', '--release', '--target', 'aarch64-linux-android',
                '-p', 'wv-phone-bridge', '--lib', '--', '-C', 'link-arg=-Wl,-z,max-page-size=16384',
                '-C', 'link-arg=-Wl,-z,common-page-size=16384'], env=env, check=True)
destination=root/'apps/android/app/src/main/jniLibs/arm64-v8a';destination.mkdir(parents=True,exist_ok=True)
shutil.copy2(root/'target/aarch64-linux-android/release/libwv_phone_bridge.so',destination/'libwv_phone_bridge.so')
assets=root/'apps/android/app/src/main/assets'
shutil.copy2(root/'THIRD_PARTY_NOTICES.txt',assets/'THIRD_PARTY_NOTICES.txt')
license_assets=assets/'licenses'
if license_assets.exists():shutil.rmtree(license_assets)
shutil.copytree(root/'licenses',license_assets)
with tempfile.TemporaryDirectory(prefix='walletvault-export-test-') as temporary:
    fixture=Path(temporary)/'phone-export.test.json'
    test_env=dict(env,WALLETVAULT_SYNTHETIC_EXPORT_FIXTURE=str(fixture))
    subprocess.run(['cargo','test','--locked','-p','wv-core','--features','tpm-short','--lib','tpm_short::compact::tests::private_key_export_has_distinct_authenticated_purpose_and_one_qr','--','--exact'],env=test_env,check=True)
    pin_fixture=Path(temporary)/'phone-pin-change.test.json'
    subprocess.run(['cargo','run','--locked','-p','wv-core','--example','phone_pin_change_fixture','--',str(pin_fixture)],env=env,check=True)
    exchange_fixture=Path(temporary)/'phone-monero-exchange.test.json'
    subprocess.run(['cargo','test','--locked','-p','wv-core','--features','monero-pc,tpm-short','--lib','cross_pc_images_use_real_phone_release_and_emit_private_native_fixture'],env=dict(env,WALLETVAULT_SYNTHETIC_XMR_EXCHANGE_FIXTURE=str(exchange_fixture)),check=True)
    if not exchange_fixture.is_file():raise SystemExit('Synthetic Monero exchange test fixture was not generated.')
    usb_setup = Path(temporary) / 'usb-setup.test.json'
    subprocess.run(['cargo', 'test', '--locked', '-p', 'wv-phone-bridge', '--lib',
                    'setup_tests::unified_usb_setup_and_existing_pair_provision_use_the_real_bridge',
                    '--', '--exact'], env=dict(env, WALLETVAULT_USB_SETUP_FIXTURE=str(usb_setup)), check=True)
    usb_request = Path(temporary) / 'usb-request.test.json'
    subprocess.run(['cargo', 'run', '--locked', '-p', 'wv-core', '--example', 'usb_request_fixture',
                    '--', str(usb_request)], env=env, check=True)
    if not usb_setup.is_file() or not usb_request.is_file():
        raise SystemExit('Synthetic USB test fixtures were not generated.')
    test_env = dict(env, WV_EXPORT_TEST_FIXTURE=str(fixture), WV_PIN_CHANGE_TEST_FIXTURE=str(pin_fixture),
                    WV_MONERO_EXCHANGE_TEST_FIXTURE=str(exchange_fixture),
                    WV_USB_SETUP_TEST_FIXTURE=str(usb_setup), WV_USB_REQUEST_TEST_FIXTURE=str(usb_request))
    variant=args.variant.capitalize()
    subprocess.run([*gradle,'test'+variant+'UnitTest','assemble'+variant,'lint'+variant],env=test_env,check=True)
apk = Path('apps/android/app/build/outputs/apk') / args.variant / f'app-{args.variant}.apk'
subprocess.run(['python3', 'scripts/check-android-dex.py', str(apk)], check=True)
print(f'APK: {apk}')
