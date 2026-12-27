"""Render the Chinese download guide from the files passed to gh release create."""
import sys
from pathlib import Path
from urllib.parse import quote

TEMPLATE = Path(__file__).resolve().parents[1] / ".github/release-template.md"


def format_size(size):
    return f"{size / 2**30:.2f} GiB" if size >= 2**30 else f"{size / 2**20:.1f} MiB"


def render(repo, version, assets):
    tag = quote(version, safe="")
    download = f"{repo}/releases/download/{tag}"
    fields = {"repo": repo, "version": version, "tag": tag, "split_help": ""}
    for edition in ("lite", "standard", "full"):
        installer = f"InvoiceDesk-{edition}-Setup.exe"
        setup = next((p for p in assets if p.name == installer), None)
        if not setup:
            raise ValueError(f"Missing release asset: {installer}")
        fields[f"{edition}_setup_url"] = f"{download}/{installer}"
        fields[f"{edition}_setup_size"] = format_size(setup.stat().st_size)
        name = f"InvoiceDesk-win-x64-{edition}.zip"
        parts = sorted(p for p in assets if p.name == name or p.name.startswith(name + "."))
        if not parts:
            raise ValueError(f"Missing release asset: {name}")
        size = sum(p.stat().st_size for p in parts)
        fields[f"{edition}_size"] = format_size(size)
        fields[f"{edition}_url"] = f"{download}/{parts[0].name}"
        fields[f"{edition}_parts"] = ""
        if parts[0].name != name:
            fields["split_help"] = (
                "**分卷下载**：便携版链接为第 1 卷。请将同一版本的所有分卷下载到同一文件夹，"
                "用 7-Zip 打开 `.zip.001` 解压。表中大小为各分卷合计。\n\n"
            )
            fields[f"{edition}_parts"] = "（第 1 卷）" + "".join(
                f" [第 {i} 卷]({download}/{part.name})" for i, part in enumerate(parts[1:], 2)
            )
    return TEMPLATE.read_text(encoding="utf-8").format_map(fields)


if __name__ == "__main__":
    print(render(sys.argv[1], sys.argv[2], [Path(arg) for arg in sys.argv[3:]]))
