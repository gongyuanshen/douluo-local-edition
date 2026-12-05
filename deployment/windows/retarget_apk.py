"""Retarget a compatible Douluo Local Edition APK to a self-hosted unicast IPv4 (public/private) or 127.0.0.1 address and re-sign with user keys."""
import argparse
from copy import copy
import hashlib
from importlib.metadata import version
from ipaddress import IPv4Address
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
from zipfile import ZipFile

import UnityPy

RUNTIME_ENTRY = "assets/bin/Data/9acf6d941502e420a8850019395c96e7"
GATEWAY_ENTRY = "assets/bin/Data/eaef52237313496f9ee9db10c52e4a14"
HOT_UPDATE_ENTRY = "assets/bin/Data/a4c106b10841493282886ed47dc8db8c"
RUNTIME_NAME = "Douluo.Reborn.Runtime.dll"
SIGNATURE_RE = re.compile(r"META-INF/(?:MANIFEST\.MF|[^/]+\.(?:SF|RSA|DSA|EC))$", re.I)


def check(condition, message):
    if not condition:
        raise ValueError(message)


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest().upper()


def validate_client_address(client_address: str) -> IPv4Address:
    try:
        addr = IPv4Address(client_address)
    except ValueError as exc:
        raise ValueError(f"ClientAddress must be a canonical IPv4 address: {client_address}") from exc
    check(str(addr) == client_address, f"ClientAddress must be canonical IPv4 without leading zeros or spaces: {client_address}")
    b = addr.packed
    if b[0] == 0 or (b[0] == 127 and client_address != "127.0.0.1") or (b[0] == 169 and b[1] == 254) or b[0] >= 224:
        raise ValueError(
            "ClientAddress must be a valid unicast IPv4 address (public, private, CGNAT, or 127.0.0.1); "
            f"unspecified, link-local, multicast, broadcast, and non-127.0.0.1 loopback addresses are rejected: {client_address}"
        )
    return addr


def resolve_profile(actual_pkg: str, client_address: str) -> dict:
    validate_client_address(client_address)
    if actual_pkg == "com.hhgame.dlhh.local.lan":
        mode, package, channel = "lan", "com.hhgame.dlhh.local.lan", "lan"
    elif actual_pkg == "com.hhgame.dlhh.local":
        check(
            client_address == "127.0.0.1",
            "USB base APK 'com.hhgame.dlhh.local' only supports ClientAddress 127.0.0.1; "
            f"use the universal template APK 'com.hhgame.dlhh.local.lan' for {client_address}."
        )
        mode, package, channel = "usb", "com.hhgame.dlhh.local", "local"
    else:
        raise ValueError(
            f"Unsupported base APK package '{actual_pkg}'. Expected 'com.hhgame.dlhh.local.lan' or 'com.hhgame.dlhh.local'."
        )
    base_url = f"http://{client_address}:44089"
    return {
        "mode": mode,
        "host": client_address,
        "port": 19080,
        "base_url": base_url,
        "package": package,
        "channel": channel,
        "channel_url": f"{base_url}/client-updates/channels/{channel}/shell-4.json",
        "apk_url": f"{base_url}/client-updates/releases/huanghun-local-4.2.apk",
    }


def run_cmd(args, cwd=None) -> str:
    proc = subprocess.run([str(a) for a in args], cwd=cwd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if proc.returncode != 0:
        detail = (proc.stderr or "").strip() or (proc.stdout or "").strip()
        raise RuntimeError(f"Command failed (exit {proc.returncode}): {args[0]}: {detail}")
    return proc.stdout


def dump_badging(aapt2: Path, apk_path: Path, work_dir: Path) -> str:
    # aapt2 on Windows can fail on non-ASCII paths; run from parent with ASCII name or stage an ASCII copy.
    if apk_path.name.isascii():
        return run_cmd([aapt2, "dump", "badging", apk_path.name], cwd=apk_path.parent)
    staged = work_dir / "badging-check.apk"
    shutil.copy2(apk_path, staged)
    try:
        return run_cmd([aapt2, "dump", "badging", staged.name], cwd=work_dir)
    finally:
        staged.unlink(missing_ok=True)


def read_textasset(raw: bytes, expected_name: str):
    env = UnityPy.load(raw)
    check(len(env.objects) == 1, f"Standalone TextAsset '{expected_name}' must contain exactly one object")
    obj = env.objects[0]
    check(obj.type.name == "TextAsset", f"Expected TextAsset for '{expected_name}', got {obj.type.name}")
    tree = obj.read_typetree()
    check(tree["m_Name"] == expected_name, f"Unexpected TextAsset name: expected '{expected_name}', got '{tree['m_Name']}'")
    return obj, tree


def patch_json_textasset(raw: bytes, expected_name: str, updates: dict) -> tuple[bytes, dict]:
    obj, tree = read_textasset(raw, expected_name)
    config = json.loads(tree["m_Script"])
    config.update(updates)
    tree["m_Script"] = json.dumps(config, ensure_ascii=False, indent=2) + "\n"
    obj.save_typetree(tree)
    result = obj.assets_file.save()
    _, roundtrip = read_textasset(result, expected_name)
    check(roundtrip == tree, f"TextAsset round-trip serialization check failed for {expected_name}")
    return result, config


def patch_binary_textasset(raw: bytes, expected_name: str, payload: bytes) -> bytes:
    obj, tree = read_textasset(raw, expected_name)
    tree["m_Script"] = payload.decode("utf-8", errors="surrogateescape")
    obj.save_typetree(tree)
    result = obj.assets_file.save()
    _, roundtrip = read_textasset(result, expected_name)
    check(roundtrip["m_Script"].encode("utf-8", errors="surrogateescape") == payload, f"Binary TextAsset round-trip failed for {expected_name}")
    return result


def extract_runtime_bytes(raw: bytes) -> bytes:
    _, tree = read_textasset(raw, RUNTIME_NAME)
    return tree["m_Script"].encode("utf-8", errors="surrogateescape")


def main():
    parser = argparse.ArgumentParser(description="Retarget and re-sign a compatible Douluo Local Edition APK.")
    parser.add_argument("--input-apk", required=True, type=Path)
    parser.add_argument("--output-apk", required=True, type=Path)
    parser.add_argument("--client-address", required=True)
    parser.add_argument("--keys-dir", required=True, type=Path)
    parser.add_argument("--dotnet", required=True, type=Path)
    parser.add_argument("--tool-dll", required=True, type=Path)
    parser.add_argument("--java", required=True, type=Path)
    parser.add_argument("--android-tools", required=True, type=Path)
    parser.add_argument("--channel-output", type=Path, default=None)
    parser.add_argument("--channel-root", type=Path, default=None)
    parser.add_argument("--verification-output", type=Path, default=None)
    args = parser.parse_args()

    check(not sys.flags.optimize, "Do not run with Python optimization (-O); integrity assertions must remain active.")
    check(version("UnityPy") == "1.25.4", f"UnityPy 1.25.4 is required, found {version('UnityPy')}")
    check(
        not (args.channel_output is not None and args.channel_root is not None),
        "Specify at most one of --channel-output or --channel-root.",
    )

    validate_client_address(args.client_address)
    input_apk = args.input_apk.resolve()
    output_apk = args.output_apk.resolve()
    keys_dir = args.keys_dir.resolve()
    verification_output = (args.verification_output or output_apk.with_suffix(output_apk.suffix + ".verification.json")).resolve()

    check(input_apk.is_file() and not input_apk.is_symlink(), f"Input APK not found or is a link: {input_apk}")
    check(input_apk != output_apk, "Output APK path must differ from Input APK path.")
    check(not output_apk.exists(), f"Refusing to overwrite existing output APK: {output_apk}")

    private_pem = keys_dir / "channel-signing-private.pem"
    public_key_json = keys_dir / "channel-public-key.json"
    keystore_p12 = keys_dir / "apk-signing.p12"
    password_file = keys_dir / "apk-signing.password"
    for req in (private_pem, public_key_json, keystore_p12, password_file):
        check(req.is_file(), f"Required key file missing: {req} (run init-keys.ps1 first)")

    public_key = json.loads(public_key_json.read_text(encoding="utf-8-sig"))
    check(public_key.get("key_size") == 4096 and public_key.get("rsa_modulus") and public_key.get("rsa_exponent"),
          "Invalid channel-public-key.json: expected 4096-bit RSA public key")

    aapt2 = args.android_tools / "aapt2.exe"
    zipalign = args.android_tools / "zipalign.exe"
    apksigner = args.android_tools / "lib/apksigner.jar"
    for tool_path in (args.dotnet, args.tool_dll, args.java, aapt2, zipalign, apksigner):
        check(tool_path.is_file(), f"Required tool file not found: {tool_path}")

    cert_info = json.loads(run_cmd([args.dotnet, args.tool_dll, "cert-sha256", keystore_p12, password_file]))
    expected_cert = cert_info["certificateSha256"].upper()
    check(len(expected_cert) == 64, "Invalid certificate SHA-256 from keystore")

    output_apk.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(prefix="retarget-", dir=output_apk.parent) as temp_str:
        work = Path(temp_str)
        input_badging = dump_badging(aapt2, input_apk, work)
        pkg_match = re.search(r"package:\s+name='([^']+)'\s+versionCode='(\d+)'\s+versionName='([^']+)'", input_badging)
        check(pkg_match is not None, "Unable to read Android package identity from input APK via aapt2.")
        actual_pkg, version_code, version_name = pkg_match.group(1), int(pkg_match.group(2)), pkg_match.group(3)
        profile = resolve_profile(actual_pkg, args.client_address)

        replacements = {}
        with ZipFile(input_apk, "r") as source:
            names = source.namelist()
            check(len(names) == len(set(names)), "Input APK contains duplicate ZIP entries.")
            for required_entry in (GATEWAY_ENTRY, HOT_UPDATE_ENTRY, RUNTIME_ENTRY):
                check(required_entry in names, f"Input APK is missing expected Unity asset entry: {required_entry}")

            gw_patched, gw_cfg = patch_json_textasset(
                source.read(GATEWAY_ENTRY),
                "GatewayConfig",
                {
                    "host": profile["host"],
                    "port": profile["port"],
                    "use_tls": False,
                    "content_base_url": profile["base_url"],
                    "image_base_url": profile["base_url"],
                },
            )
            replacements[GATEWAY_ENTRY] = gw_patched

            hu_patched, hu_cfg = patch_json_textasset(
                source.read(HOT_UPDATE_ENTRY),
                "HotUpdateConfig",
                {
                    "channel_url": profile["channel_url"],
                    "rsa_modulus": public_key["rsa_modulus"],
                    "rsa_exponent": public_key["rsa_exponent"],
                },
            )
            replacements[HOT_UPDATE_ENTRY] = hu_patched

            orig_runtime_raw = source.read(RUNTIME_ENTRY)
            orig_runtime_dll = extract_runtime_bytes(orig_runtime_raw)
            check(orig_runtime_dll[:2] == b"MZ", "Embedded Douluo.Reborn.Runtime.dll is not a valid PE assembly.")
            in_dll = work / "Runtime.in.dll"
            out_dll = work / "Runtime.out.dll"
            in_dll.write_bytes(orig_runtime_dll)

            patch_res = json.loads(run_cmd([args.dotnet, args.tool_dll, "patch-runtime", in_dll, out_dll, profile["mode"], profile["host"]]))
            patched_runtime_dll = out_dll.read_bytes()
            if patch_res["changed"]:
                replacements[RUNTIME_ENTRY] = patch_binary_textasset(orig_runtime_raw, RUNTIME_NAME, patched_runtime_dll)

            unsigned_apk = work / "unsigned.apk"
            with ZipFile(unsigned_apk, "x") as target:
                target.comment = source.comment
                for entry in source.infolist():
                    if SIGNATURE_RE.fullmatch(entry.filename):
                        continue
                    payload = replacements.get(entry.filename)
                    target.writestr(copy(entry), payload if payload is not None else source.read(entry))

        aligned_apk = work / "aligned.apk"
        signed_apk = work / "signed.apk"
        run_cmd([zipalign, "-P", "16", "4", unsigned_apk, aligned_apk], cwd=work)

        apksigner_cmd = [
            args.java,
            f"-Djava.io.tmpdir={work}",
            "--enable-native-access=ALL-UNNAMED",
            "-jar",
            apksigner,
        ]
        pw_arg = "file:" + str(password_file)
        run_cmd(
            apksigner_cmd + [
                "sign",
                "--ks", keystore_p12,
                "--ks-key-alias", "local-apk",
                "--ks-pass", pw_arg,
                "--key-pass", pw_arg,
                "--v1-signing-enabled", "false",
                "--v2-signing-enabled", "true",
                "--v3-signing-enabled", "true",
                "--v4-signing-enabled", "false",
                "--out", signed_apk,
                aligned_apk,
            ],
            cwd=work,
        )

        sig_out = run_cmd(apksigner_cmd + ["verify", "--verbose", "--print-certs", signed_apk], cwd=work)
        certs = [c.upper() for c in re.findall(r"Signer #1 certificate SHA-256 digest:\s*([0-9a-fA-F]+)", sig_out)]
        check(certs == [expected_cert], f"Signed APK certificate mismatch: expected {expected_cert}, got {certs}")
        check(
            all(f"Verified using {v} scheme (APK Signature Scheme {v}): true" in sig_out for v in ("v2", "v3")),
            "Signed APK failed v2/v3 signature scheme verification.",
        )
        run_cmd([zipalign, "-c", "-P", "16", "4", signed_apk], cwd=work)

        out_badging = run_cmd([aapt2, "dump", "badging", signed_apk.name], cwd=work)
        check(f"package: name='{profile['package']}'" in out_badging, "Output APK package identity verification failed.")

        with ZipFile(input_apk, "r") as a, ZipFile(signed_apk, "r") as b:
            before = [n for n in a.namelist() if not SIGNATURE_RE.fullmatch(n)]
            after = [n for n in b.namelist() if not SIGNATURE_RE.fullmatch(n)]
            check(before == after and a.comment == b.comment, "APK payload set, order, or ZIP comment changed unexpectedly.")
            changed = sorted(n for n in before if a.read(n) != b.read(n))
            allowed = set(replacements.keys())
            check(set(changed) <= allowed, f"Unexpected APK payload modifications: {changed}")
            check(HOT_UPDATE_ENTRY in changed or a.read(HOT_UPDATE_ENTRY) == b.read(HOT_UPDATE_ENTRY), "HotUpdateConfig verification failed")
            if patch_res["changed"]:
                check(RUNTIME_ENTRY in changed, "Expected Runtime entry to change for new LAN origin.")
            else:
                check(RUNTIME_ENTRY not in changed, "Runtime entry changed unexpectedly when origin was unchanged.")

            _, final_gw = read_textasset(b.read(GATEWAY_ENTRY), "GatewayConfig")
            final_gw_obj = json.loads(final_gw["m_Script"])
            check(
                final_gw_obj["host"] == profile["host"]
                and final_gw_obj["port"] == profile["port"]
                and final_gw_obj["use_tls"] is False
                and final_gw_obj["content_base_url"] == profile["base_url"]
                and final_gw_obj["image_base_url"] == profile["base_url"],
                "Final GatewayConfig verification failed.",
            )
            _, final_hu = read_textasset(b.read(HOT_UPDATE_ENTRY), "HotUpdateConfig")
            final_hu_obj = json.loads(final_hu["m_Script"])
            check(
                final_hu_obj["channel_url"] == profile["channel_url"]
                and final_hu_obj["rsa_modulus"] == public_key["rsa_modulus"]
                and final_hu_obj["rsa_exponent"] == public_key["rsa_exponent"],
                "Final HotUpdateConfig verification failed.",
            )
            final_runtime_bytes = extract_runtime_bytes(b.read(RUNTIME_ENTRY))
            check(hashlib.sha256(final_runtime_bytes).hexdigest().upper() == patch_res["sha256"].upper(),
                  "Final APK Runtime SHA-256 mismatch.")

        signed_apk.replace(output_apk)

    channel_result = None
    channel_out = None
    if args.channel_output is not None:
        channel_out = args.channel_output.resolve()
    elif args.channel_root is not None:
        channel_out = (args.channel_root.resolve() / profile["channel"] / "shell-4.json").resolve()
    if channel_out is not None:
        content_version = str(hu_cfg.get("current_content_version") or version_name)
        shell_api = int(hu_cfg.get("shell_api") or 4)
        channel_json = run_cmd([
            args.dotnet,
            args.tool_dll,
            "sign-channel",
            output_apk,
            private_pem,
            public_key_json,
            profile["apk_url"],
            channel_out,
            content_version,
            str(version_code),
            str(shell_api),
            "1",
        ])
        channel_result = json.loads(channel_json)

    report = {
        "mode": profile["mode"],
        "package": profile["package"],
        "versionCode": version_code,
        "versionName": version_name,
        "clientAddress": profile["host"],
        "gateway": f"{profile['host']}:{profile['port']}",
        "contentBaseUrl": profile["base_url"],
        "channelUrl": profile["channel_url"],
        "inputApkSha256": sha256_file(input_apk),
        "outputApk": str(output_apk),
        "outputApkSha256": sha256_file(output_apk),
        "outputApkBytes": output_apk.stat().st_size,
        "certificateSha256": expected_cert,
        "signatureSchemes": ["v2", "v3"],
        "aligned16KiB": True,
        "runtimePatch": patch_res,
        "payloads": {
            "changed": changed,
            "unchanged": len(before) - len(changed),
            "total": len(before),
        },
        "signedChannel": channel_result,
    }
    verification_output.parent.mkdir(parents=True, exist_ok=True)
    verification_output.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False))


if __name__ == "__main__":
    main()
