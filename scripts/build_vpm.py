#!/usr/bin/env python3
"""Build a static VPM repository (ZIP packages, SHA256, index.json, index.html)."""

from __future__ import annotations

import argparse
import hashlib
import html
import json
import os
import shutil
import zipfile
from pathlib import Path
from urllib.parse import quote

IGNORED_NAMES = {".DS_Store", "Thumbs.db", "__pycache__"}


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def should_ignore(rel_path: Path) -> bool:
    return any(part in IGNORED_NAMES or part.startswith(".git") for part in rel_path.parts)


def create_package_zip(pkg_dir: Path, zip_path: Path) -> str:
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    files = sorted(
        p for p in pkg_dir.rglob("*")
        if p.is_file() and not should_ignore(p.relative_to(pkg_dir))
    )
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for file_path in files:
            arcname = file_path.relative_to(pkg_dir).as_posix()
            zf.write(file_path, arcname)
    return sha256_file(zip_path)


def build_index_html(repo_meta: dict, packages: dict) -> str:
    repo_name = html.escape(repo_meta.get("name", "VPM Repository"))
    repo_url = repo_meta.get("url", "")
    vcc_add_url = f"vcc://vpm/addRepo?url={quote(repo_url, safe='')}" if repo_url else "#"

    rows = []
    for pkg_name, pkg_info in sorted(packages.items()):
        versions = pkg_info.get("versions", {})
        for ver, meta in sorted(versions.items(), reverse=True):
            display = html.escape(meta.get("displayName", pkg_name))
            desc = html.escape(meta.get("description", ""))
            dl_url = html.escape(meta.get("url", ""))
            rows.append(
                f"<li><strong>{display}</strong> (<code>{html.escape(pkg_name)}</code> v{html.escape(ver)})"
                f"<br><small>{desc}</small>"
                f"<br><a href=\"{dl_url}\">Download ZIP</a></li>"
            )

    packages_html = "\n".join(rows) if rows else "<li>No packages found.</li>"
    escaped_url = html.escape(repo_url)

    return f"""<!DOCTYPE html>
<html lang="ja">
<head>
  <meta charset="UTF-8">
  <meta name="viewport" content="width=device-width, initial-scale=1.0">
  <title>{repo_name}</title>
  <style>
    body {{ font-family: system-ui, -apple-system, sans-serif; max-width: 780px; margin: 40px auto; padding: 0 16px; line-height: 1.6; color: #222; }}
    .btn {{ display: inline-block; padding: 10px 18px; background: #2563eb; color: #fff; text-decoration: none; border-radius: 6px; font-weight: 600; }}
    code {{ background: #f3f4f6; padding: 2px 6px; border-radius: 4px; }}
    li {{ margin-bottom: 14px; }}
  </style>
</head>
<body>
  <h1>{repo_name}</h1>
  <p><a class="btn" href="{html.escape(vcc_add_url)}">ALCOM / VCC にリポジトリを追加</a></p>
  <p>リポジトリ URL: <code>{escaped_url}</code></p>
  <h2>公開パッケージ一覧</h2>
  <ul>
    {packages_html}
  </ul>
</body>
</html>
"""


def build_repository(
    packages_dir: Path,
    output_dir: Path,
    base_url: str,
    repo_name: str,
    repo_author: str,
    repo_id: str,
) -> None:
    if output_dir.exists():
        shutil.rmtree(output_dir)
    output_dir.mkdir(parents=True, exist_ok=True)

    normalized_base = base_url.rstrip("/")
    packages_out: dict[str, dict] = {}

    if not packages_dir.exists():
        raise FileNotFoundError(f"Packages directory not found: {packages_dir}")

    for pkg_dir in sorted(p for p in packages_dir.iterdir() if p.is_dir()):
        manifest_path = pkg_dir / "package.json"
        if not manifest_path.is_file():
            continue

        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        pkg_name = manifest["name"]
        pkg_version = manifest["version"]

        zip_filename = f"{pkg_name}-{pkg_version}.zip"
        zip_path = output_dir / "packages" / zip_filename
        zip_sha256 = create_package_zip(pkg_dir, zip_path)

        pkg_url = f"{normalized_base}/packages/{zip_filename}" if normalized_base else f"packages/{zip_filename}"

        version_entry = dict(manifest)
        version_entry["url"] = pkg_url
        version_entry["zipSHA256"] = zip_sha256

        packages_out.setdefault(pkg_name, {"versions": {}})["versions"][pkg_version] = version_entry

    index_url = f"{normalized_base}/index.json" if normalized_base else "index.json"
    index_data = {
        "name": repo_name,
        "author": repo_author,
        "url": index_url,
        "id": repo_id,
        "packages": packages_out,
    }

    (output_dir / "index.json").write_text(
        json.dumps(index_data, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )
    (output_dir / "index.html").write_text(
        build_index_html(index_data, packages_out),
        encoding="utf-8",
    )


def main() -> None:
    parser = argparse.ArgumentParser(description="Build VPM repository artifacts.")
    parser.add_argument("--packages-dir", default="Packages", help="Directory containing VPM packages.")
    parser.add_argument("--output", default="public", help="Output directory for generated site.")
    parser.add_argument("--base-url", default=os.environ.get("VPM_BASE_URL", ""), help="Base URL where the repository is hosted.")
    parser.add_argument("--repo-name", default=os.environ.get("VPM_REPO_NAME", "Shared Asset Browser VPM Repo"))
    parser.add_argument("--repo-author", default=os.environ.get("VPM_REPO_AUTHOR", "Local"))
    parser.add_argument("--repo-id", default=os.environ.get("VPM_REPO_ID", "com.local.vpm-repo"))
    args = parser.parse_args()

    build_repository(
        packages_dir=Path(args.packages_dir),
        output_dir=Path(args.output),
        base_url=args.base_url,
        repo_name=args.repo_name,
        repo_author=args.repo_author,
        repo_id=args.repo_id,
    )


if __name__ == "__main__":
    main()
