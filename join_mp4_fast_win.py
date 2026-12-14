"""Stream-copy compatible MP4 clips from each immediate subdirectory."""

import argparse
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path


def natural_key(path: Path):
    parts = re.split(r"([0-9]+)", path.name.casefold())
    return [(int(part), len(part)) if i % 2 else part for i, part in enumerate(parts)], path.name


def write_concat_list(list_path: Path, files):
    with list_path.open("w", encoding="utf-8", newline="\n") as stream:
        for path in files:
            name = path.as_posix()
            if "\n" in name or "\r" in name:
                raise ValueError(f"文件名含换行符，无法写入 FFmpeg 列表：{name!r}")
            # End the quoted segment, escape the apostrophe, then resume quoting.
            escaped = name.replace("'", "'\\''")
            stream.write(f"file '{escaped}'\n")


def join_one_folder(ffmpeg: str, folder: Path, destination: Path, overwrite: bool):
    files = sorted(
        (p for p in folder.iterdir() if p.suffix.casefold() == ".mp4" and p.is_file()),
        key=natural_key,
    )
    if not files:
        return False

    if destination.is_dir():
        raise IsADirectoryError(f"输出位置是目录：{destination}")
    exists = destination.exists()
    if exists and not overwrite:
        print(f"[跳过] {destination} 已存在")
        return True

    total_bytes = sum(p.stat().st_size for p in files)
    destination.parent.mkdir(parents=True, exist_ok=True)
    start = time.perf_counter()
    with tempfile.TemporaryDirectory(prefix=".clipjoin-", dir=destination.parent) as tmp:
        concat = Path(tmp) / "clips.txt"
        partial = Path(tmp) / "merged.mp4"
        write_concat_list(concat, files)
        cmd = [
            ffmpeg, "-nostdin", "-loglevel", "error", "-xerror",
            "-f", "concat", "-safe", "0", "-i", str(concat),
            "-map", "0:V:0", "-map", "0:a:0?", "-c", "copy",
            "-movflags", "+faststart", "-n", str(partial),
        ]
        with tempfile.NamedTemporaryFile(dir=destination.parent, prefix="ffmpeg-", suffix=".log",
                                         delete=False) as log:
            result = subprocess.run(cmd, stdout=subprocess.DEVNULL, stderr=log)
        log_path = Path(log.name)
        if result.returncode or log_path.stat().st_size or not partial.is_file() or not partial.stat().st_size:
            raise RuntimeError(f"FFmpeg 未能完整合并文件，退出码 {result.returncode}，日志见 {log_path}")
        log_path.unlink()

        # Publish in one step. Preserve files that appeared while FFmpeg was running.
        if exists and overwrite:
            partial.replace(destination)
        elif os.name == "nt":
            partial.rename(destination)  # Windows rename fails if the destination exists.
        else:
            os.link(partial, destination)  # POSIX rename would silently overwrite.

    elapsed = time.perf_counter() - start
    print(f"{folder.name}\t{len(files)}\t{total_bytes / 1024**3:.3f} GiB\t{elapsed:.2f}s")
    return True


def main():
    parser = argparse.ArgumentParser(description="按自然顺序快速合并各一级子目录中的 MP4，仅适用于音视频参数一致的片段。")
    parser.add_argument("input", type=Path, help="包含视频子目录的输入目录")
    parser.add_argument("output", nargs="?", type=Path, help="输出目录，默认为输入目录旁的 <目录名>_out")
    parser.add_argument("--overwrite", action="store_true", help="成功后替换已有文件，默认跳过")
    args = parser.parse_args()

    ffmpeg = shutil.which("ffmpeg")
    if not ffmpeg:
        raise RuntimeError("未找到 ffmpeg，请将其加入 PATH。")
    source = args.input.expanduser().resolve()
    if not source.is_dir():
        raise NotADirectoryError(f"输入目录不存在：{source}")
    output = (args.output.expanduser() if args.output else source.parent / (source.name + "_out")).resolve()
    if output == source or source in output.parents:
        raise ValueError("输出目录不能与输入目录相同或位于其内部。")

    folders = sorted((p for p in source.iterdir() if p.is_dir()), key=natural_key)
    sources = {source, *(folder.resolve() for folder in folders)}
    destinations = set()
    failed = False
    found = False
    for folder in folders:
        try:
            name = re.sub(r'[<>:"/\\|?*\x00-\x1F]', "_", folder.name).strip(" .") or "output"
            target = (output / name).resolve()
            if target.parent != output or target in sources or sources.intersection(target.parents):
                raise ValueError(f"输出位置与源目录重叠或跳出输出目录：{target}")
            if target in destinations:
                raise ValueError(f"多个任务具有相同的输出目录：{target}")
            destinations.add(target)
            if join_one_folder(ffmpeg, folder, target / (name + ".mp4"), args.overwrite):
                found = True
        except (OSError, RuntimeError, ValueError) as exc:
            failed = True
            print(f"[失败] {folder.name} — {exc}", file=sys.stderr)

    if not found and not failed:
        raise RuntimeError("未在一级子目录中找到 MP4 文件。")
    return int(failed)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except KeyboardInterrupt:
        sys.exit(130)
    except (OSError, RuntimeError, ValueError) as error:
        print(f"[错误] {error}", file=sys.stderr)
        sys.exit(1)
