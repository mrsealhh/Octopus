#!/usr/bin/env python3
"""Publishes one platform job's files to the GitHub release of a tag, without waiting for the other platforms.

    tools/publish-github-release.py --tag v1.2.1112 --dist dist --repo AIDotNet/Octopus [--notes-file notes.md] [--key key.pem]

Every platform job runs this on its own files (<dist> holds only that job's packages). It
  1. creates the release when it is the first (or finds the one another job just created),
  2. uploads <dist>'s files (--clobber: a re-run replaces them),
  3. with --key, merges this job's packages into update.json + update.json.sig of the release and uploads them.

Jobs of one release merge concurrently and GitHub has no compare-and-swap, so after uploading a job waits a moment and checks
that its own packages are still listed in the manifest; if another job's upload overwrote it, it merges again. The wait is
longer than an upload takes, so a manifest that lost an entry is always noticed by the job that owns the entry.
Needs the gh CLI (GH_TOKEN) and, for signing, openssl.
"""
import argparse
import base64
import binascii
import json
import os
import random
import re
import shutil
import subprocess
import sys
import tempfile
import time

HERE = os.path.dirname(os.path.abspath(__file__))
MANIFEST = "update.json"
SIGNATURE = "update.json.sig"
SETTLE_SECONDS = int(os.environ.get("OCTOPUS_MANIFEST_SETTLE_SECONDS", "20"))
ATTEMPTS = 10
UPLOAD_ATTEMPTS = 4
MANIFEST_ABSENT_CHECKS = 3
MANIFEST_ABSENT_BACKOFF_SECONDS = 1.5


def gh(*args: str, check: bool = True) -> subprocess.CompletedProcess:
    return subprocess.run(["gh", *args], check=check, capture_output=True, text=True)


def find_openssl() -> str:
    found = shutil.which("openssl")
    if found:
        return found
    # A Windows runner's bash has it, but the PATH of a native Python may not list Git's folders.
    for folder in (os.environ.get("ProgramFiles", r"C:\Program Files"), os.environ.get("ProgramW6432", r"C:\Program Files")):
        for sub in (r"Git\usr\bin", r"Git\mingw64\bin"):
            candidate = os.path.join(folder, sub, "openssl.exe")
            if os.path.isfile(candidate):
                return candidate
    raise FileNotFoundError("openssl was not found")


def derive_public_key(openssl: str, key: str, out_path: str) -> str:
    subprocess.run([openssl, "pkey", "-in", key, "-pubout", "-out", out_path], check=True, capture_output=True, text=True)
    return out_path


def verify_signature(openssl: str, pub_key: str, manifest_path: str, sig_path: str, der_path: str) -> bool:
    """Verifies update.json.sig (base64 DER ECDSA/SHA-256 signature written by make-update-manifest.py)."""
    with open(sig_path, encoding="ascii", errors="ignore") as f:
        text = "".join(f.read().split())
    if not text:
        return False
    try:
        der = base64.b64decode(text, validate=True)
    except (ValueError, binascii.Error):
        return False
    with open(der_path, "wb") as f:
        f.write(der)
    res = subprocess.run(
        [openssl, "dgst", "-sha256", "-verify", pub_key, "-signature", der_path, manifest_path],
        check=False,
        capture_output=True,
        text=True,
    )
    return res.returncode == 0


def is_permanent_gh_error(detail: str) -> bool:
    """Returns True for permanent auth/permission/missing-repo/missing-release errors that should fail fast."""
    lower = detail.lower()
    if "rate limit" in lower or "secondary rate" in lower:
        return False
    if any(token in lower for token in (
        "http 401",
        "401 unauthorized",
        "bad credentials",
        "gh auth login",
        "authentication failed",
        "requires authentication",
        "resource not accessible by integration",
        "http 403",
        "403 forbidden",
    )):
        return True
    # Asset-level 404s can happen transiently during concurrent --clobber deletes.
    if "releases/assets/" in lower:
        return False
    if any(token in lower for token in (
        "release not found",
        "could not resolve to a repository",
        "repository not found",
        "http 404",
    )):
        return True
    return False


def release_exists(tag: str, repo: str) -> bool:
    return gh("release", "view", tag, "--repo", repo, check=False).returncode == 0


def ensure_release(tag: str, repo: str, notes_file: str | None) -> None:
    if release_exists(tag, repo):
        return
    cmd = ["release", "create", tag, "--repo", repo, "--title", tag, "--verify-tag"]
    if "-" in tag:
        cmd.append("--prerelease")
    if notes_file and os.path.isfile(notes_file) and os.path.getsize(notes_file) > 0:
        cmd += ["--notes-file", notes_file]
    else:
        cmd.append("--generate-notes")
    created = gh(*cmd, check=False)
    if created.returncode != 0 and not release_exists(tag, repo):
        # Not "another job was first": a real failure.
        raise RuntimeError(f"gh release create failed: {created.stderr.strip()}")
    print(f"release {tag} ready")


def upload(tag: str, repo: str, paths: list[str], retries: int = UPLOAD_ATTEMPTS) -> None:
    for start in range(0, len(paths), 4):
        batch = paths[start:start + 4]
        for attempt in range(1, retries + 1):
            try:
                gh("release", "upload", tag, *batch, "--repo", repo, "--clobber")
                print("uploaded " + ", ".join(os.path.basename(p) for p in batch))
                break
            except subprocess.CalledProcessError as exc:
                detail = (exc.stderr or exc.stdout or "").strip()
                if attempt == retries or is_permanent_gh_error(detail):
                    raise
                delay = random.uniform(1.0, 3.0) * attempt
                print(f"upload retry {attempt}/{retries} for {', '.join(os.path.basename(p) for p in batch)} after error: {detail}", file=sys.stderr)
                time.sleep(delay)


def fetch_manifest(
    tag: str,
    repo: str,
    folder: str,
    *,
    own_assets: set[str] | None = None,
    absent_checks: int = MANIFEST_ABSENT_CHECKS,
    absent_backoff: float = MANIFEST_ABSENT_BACKOFF_SECONDS,
) -> str | None:
    """The release's update.json saved into folder, or None when it has none. A failed download is an error, never 'none'."""
    ignored = {MANIFEST} | (own_assets or set())
    for check in range(absent_checks + 1):
        listing = json.loads(gh("release", "view", tag, "--repo", repo, "--json", "assets").stdout)
        names = [a.get("name") for a in listing.get("assets", []) if a.get("name")]
        if MANIFEST in names:
            gh("release", "download", tag, "--repo", repo, "--pattern", MANIFEST, "--dir", folder, "--clobber")
            return os.path.join(folder, MANIFEST)
        has_other_assets = any(name not in ignored for name in names)
        if not has_other_assets or check == absent_checks:
            return None
        print(
            f"update.json absent while other release assets exist (check {check + 1}/{absent_checks}); "
            f"waiting {absent_backoff:.1f}s in case another job is mid-clobber",
            file=sys.stderr,
        )
        time.sleep(absent_backoff)
    return None


def fetch_manifest_pair(tag: str, repo: str, folder: str) -> tuple[str | None, str | None]:
    """Downloads update.json and update.json.sig into folder, or returns (None, None) if either asset is missing."""
    listing = json.loads(gh("release", "view", tag, "--repo", repo, "--json", "assets").stdout)
    names = {a.get("name") for a in listing.get("assets", [])}
    if MANIFEST not in names or SIGNATURE not in names:
        return None, None
    gh(
        "release",
        "download",
        tag,
        "--repo",
        repo,
        "--pattern",
        MANIFEST,
        "--pattern",
        SIGNATURE,
        "--dir",
        folder,
        "--clobber",
    )
    return os.path.join(folder, MANIFEST), os.path.join(folder, SIGNATURE)


def read_manifest(path: str | None) -> dict:
    if path is None:
        return {}
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def read_assets(path: str | None) -> dict:
    return read_manifest(path).get("assets", {})


def _run_gh_step(attempt: int, action):
    """Runs a gh CLI step with transient-error backoff; permanent or final-attempt errors propagate immediately."""
    try:
        return True, action()
    except subprocess.CalledProcessError as exc:
        detail = (exc.stderr or exc.stdout or "").strip()
        if attempt == ATTEMPTS or is_permanent_gh_error(detail):
            raise
        delay = random.uniform(1.5, 4.0) * min(attempt, 4)
        print(
            f"manifest merge attempt {attempt}/{ATTEMPTS} hit transient gh error ({detail}); retrying in {delay:.1f}s",
            file=sys.stderr,
        )
        time.sleep(delay)
        return False, None


def merge_manifest(tag: str, repo: str, dist: str, key: str) -> None:
    script = os.path.join(HERE, "make-update-manifest.py")
    openssl = find_openssl()
    own_assets = {
        n for n in os.listdir(dist)
        if os.path.isfile(os.path.join(dist, n)) and n not in (MANIFEST, SIGNATURE)
    }
    with tempfile.TemporaryDirectory(prefix="octopus-gh-manifest-") as tmp:
        # Derive the public key once upfront so bad keys / missing openssl fail fast without retrying.
        pub_key = derive_public_key(openssl, key, os.path.join(tmp, "update.pub.pem"))

        mine_dir = os.path.join(tmp, "mine")
        subprocess.run([sys.executable, script, "--tag", tag, "--dist", dist, "--repo", repo, "--out", mine_dir], check=True)
        mine_manifest = read_manifest(os.path.join(mine_dir, MANIFEST))
        mine = mine_manifest.get("assets", {})
        if not mine:
            print("no manifest entries for this job; leaving update.json untouched")
            return

        version = mine_manifest["version"]
        seen_assets: dict[str, dict] = dict(mine)
        seen_published_at: str | None = None

        for attempt in range(1, ATTEMPTS + 1):
            current_dir = os.path.join(tmp, f"current{attempt}")
            os.makedirs(current_dir)
            ok, current = _run_gh_step(attempt, lambda: fetch_manifest(tag, repo, current_dir, own_assets=own_assets))
            if not ok:
                continue

            current_manifest = read_manifest(current) if current else None
            valid_current = (
                isinstance(current_manifest, dict)
                and current_manifest.get("version") == version
                and isinstance(current_manifest.get("assets"), dict)
            )
            fetched_assets = current_manifest["assets"] if valid_current else {}
            if valid_current and current_manifest.get("publishedAt"):
                seen_published_at = current_manifest["publishedAt"]
            for target, entry in fetched_assets.items():
                if target not in mine:
                    seen_assets[target] = entry

            merge_source = current
            missing_from_fetched = set(seen_assets) - set(fetched_assets) - set(mine)
            if missing_from_fetched:
                union_assets = dict(sorted({**seen_assets, **fetched_assets}.items()))
                union_manifest = {
                    "schema": (current_manifest.get("schema") if valid_current else None) or 1,
                    "version": version,
                    "publishedAt": (current_manifest.get("publishedAt") if valid_current else None) or seen_published_at or mine_manifest.get("publishedAt"),
                    "notesUrl": (current_manifest.get("notesUrl") if valid_current else None) or mine_manifest.get("notesUrl"),
                    "assets": union_assets,
                }
                merge_source = os.path.join(current_dir, "union-update.json")
                with open(merge_source, "w", encoding="utf-8", newline="\n") as f:
                    json.dump(union_manifest, f, indent=2)
                    f.write("\n")
                print(
                    f"merging union manifest to preserve {len(missing_from_fetched)} previously seen target(s): "
                    f"{', '.join(sorted(missing_from_fetched))}",
                    file=sys.stderr,
                )

            out_dir = os.path.join(tmp, f"out{attempt}")
            cmd = [sys.executable, script, "--tag", tag, "--dist", dist, "--repo", repo, "--out", out_dir, "--key", key]
            if merge_source:
                cmd += ["--merge-with", merge_source]
            # Deterministic local build/sign step: do NOT catch and retry failures here.
            subprocess.run(cmd, check=True)

            # GitHub's --clobber is delete-then-create (non-atomic), so concurrent platform jobs can hit
            # HTTP 422 "ReleaseAsset.name already exists" or 404 while another job replaces update.json.
            # Retry the full fetch-merge-upload cycle on any such gh error instead of failing the whole job.
            ok, _ = _run_gh_step(
                attempt,
                lambda: upload(tag, repo, [os.path.join(out_dir, MANIFEST), os.path.join(out_dir, SIGNATURE)], retries=1),
            )
            if not ok:
                continue

            time.sleep(SETTLE_SECONDS)
            check_dir = os.path.join(tmp, f"check{attempt}")
            os.makedirs(check_dir)
            ok, pair = _run_gh_step(attempt, lambda: fetch_manifest_pair(tag, repo, check_dir))
            if not ok:
                continue
            checked_manifest_path, checked_sig_path = pair
            if checked_manifest_path is None or checked_sig_path is None:
                print(
                    f"update.json or update.json.sig missing during settle check (attempt {attempt}/{ATTEMPTS}); merging again"
                )
                time.sleep(random.uniform(1.0, 3.0))
                continue

            if not verify_signature(openssl, pub_key, checked_manifest_path, checked_sig_path, os.path.join(check_dir, "update.json.der")):
                print(
                    f"update.json and update.json.sig failed signature verification during settle check "
                    f"(attempt {attempt}/{ATTEMPTS}); merging again"
                )
                time.sleep(random.uniform(1.0, 3.0))
                continue

            checked_manifest = read_manifest(checked_manifest_path)
            listed = checked_manifest.get("assets", {}) if isinstance(checked_manifest, dict) else {}
            if isinstance(checked_manifest, dict) and checked_manifest.get("version") == version and isinstance(listed, dict):
                if checked_manifest.get("publishedAt"):
                    seen_published_at = checked_manifest["publishedAt"]
                for target, entry in listed.items():
                    if target not in mine:
                        seen_assets[target] = entry

            mine_ok = all(listed.get(target, {}).get("sha256") == entry["sha256"] for target, entry in mine.items())
            seen_ok = all(target in listed for target in seen_assets)
            version_ok = isinstance(checked_manifest, dict) and checked_manifest.get("version") == version
            if version_ok and mine_ok and seen_ok:
                print(f"update.json verified and lists {', '.join(sorted(listed))}")
                return
            missing_seen = sorted(set(seen_assets) - set(listed))
            print(
                f"update.json lost {', '.join(missing_seen or sorted(mine))} to a concurrent merge "
                f"(attempt {attempt}/{ATTEMPTS}); merging again"
            )
            time.sleep(random.uniform(1.0, 3.0))
    raise RuntimeError("update.json kept being overwritten or mismatched by other jobs")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--tag", required=True)
    parser.add_argument("--dist", required=True, help="folder with this job's release files")
    parser.add_argument("--repo", required=True, help="owner/name on GitHub")
    parser.add_argument("--notes-file", default=None)
    parser.add_argument("--key", default=os.environ.get("UPDATE_SIGNING_KEY_FILE"), help="PEM private key to sign update.json with")
    parser.add_argument("--no-manifest", action="store_true", help="upload release assets only without modifying update.json")
    args = parser.parse_args()

    if not re.match(r"^v\d+\.\d+\.\d+(-preview\.\d+)?$", args.tag):
        print(f"not a release tag: {args.tag}", file=sys.stderr)
        return 2
    files = sorted(os.path.join(args.dist, n) for n in os.listdir(args.dist)
                   if os.path.isfile(os.path.join(args.dist, n)) and n not in (MANIFEST, SIGNATURE))
    if not files:
        print(f"no files in {args.dist}", file=sys.stderr)
        return 1

    ensure_release(args.tag, args.repo, args.notes_file)
    upload(args.tag, args.repo, files)
    if args.no_manifest:
        print("manifest merge skipped (--no-manifest)")
    elif args.key:
        merge_manifest(args.tag, args.repo, args.dist, args.key)
    else:
        print("::warning::UPDATE_SIGNING_KEY is not set: no update manifest, so installed copies will not update to this release.")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except subprocess.CalledProcessError as exc:
        print(f"{' '.join(map(str, exc.cmd))} failed: {exc.stderr or exc.stdout or exc.returncode}", file=sys.stderr)
        sys.exit(1)
