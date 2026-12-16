# -*- coding: utf-8 -*-
"""准备搜索身份、剧集目录设备、播放用游客设备与 SDK 素材。

为什么需要这一步:
    /search 走签名链路, 上游要求身份是「服务端注册过的安装」。
    播放现在依赖 SDK 签名路由; 旧游客设备常能拉剧集, 但媒体接口会被回空体。
    新注册的播放设备能走 SDK 出直链, 但 video_detail 可能暂时 Code 110001。
    所以这里分开维护:
      - playback-spare.dpapi      播放 / SDK
      - playback-catalog.dpapi    剧集列表兜底
      - playback-sdk/74332/       SDK 素材

为什么不改 base_query:
    往 config.json 的 base_query 里加 iid/device_id 会让
    desktop_public_player.install() 因「键数不是 9 个」而静默返回 False。

用法:
    python prepare_identity.py <backend目录> <数据目录> <输出身份文件>
"""
import json
import os
import shutil
import sys
import tempfile
import time
from pathlib import Path


NEEDED_SDK = ("libmetasec_ml.so", "sdk-app-config.encoded")
DEFAULT_PROBE_SERIES = "7711686067681758270"
_PROBE_SERIES = DEFAULT_PROBE_SERIES


def _log(message):
    sys.stderr.write(message + "\n")


def _seed_sdk_materials(backend: Path, data: Path) -> bool:
    dst = data / "playback-sdk" / "74332"
    dst.mkdir(parents=True, exist_ok=True)
    if all((dst / name).is_file() and (dst / name).stat().st_size > 0 for name in NEEDED_SDK):
        return True

    candidates = []
    bundled = Path(sys.argv[0]).resolve().parent / "playback-sdk" / "74332"
    candidates.append(bundled)
    # 开发时脚本在 Assets/ 下, 素材也在同级
    candidates.append(Path(__file__).resolve().parent / "playback-sdk" / "74332")
    # 安装态: exe 旁 Assets/playback-sdk/74332
    candidates.append(Path(sys.argv[0]).resolve().parent.parent / "Assets" / "playback-sdk" / "74332")
    companion = Path(os.environ.get("LOCALAPPDATA", "")) / ".." / "Roaming" / "cn.guoban.desktop-companion" / "playback-sdk" / "74332"
    candidates.append(companion.resolve())
    official = Path(os.environ.get("APPDATA", "")) / "cn.guoban.desktop-companion" / "playback-sdk" / "74332"
    candidates.append(official)

    for src in candidates:
        try:
            if not src.is_dir():
                continue
            if not all((src / name).is_file() for name in NEEDED_SDK):
                continue
            for name in NEEDED_SDK:
                shutil.copy2(src / name, dst / name)
            _log(f"[identity] seeded sdk materials from {src}")
            return True
        except OSError as error:
            _log(f"[identity] sdk seed skip {src}: {error}")
    return all((dst / name).is_file() and (dst / name).stat().st_size > 0 for name in NEEDED_SDK)


def _safe_load(path, load_context, cookie_names):
    if not path.is_file():
        return None
    context = load_context(path)
    if not isinstance(context, dict):
        return None
    cookies = context.get("cookies", {})
    if not isinstance(cookies, dict) or set(cookies) - cookie_names or cookies.get("store-region-src") == "uid":
        return None
    params = context.get("params")
    if not isinstance(params, dict):
        return None
    return context


def _episodes_ok(context, read_episodes, series_id=None):
    series_id = series_id or _PROBE_SERIES
    if context is None:
        return False
    try:
        video = read_episodes(context, series_id)
        rows = video.get("video_list") if isinstance(video, dict) else None
        return isinstance(rows, list) and len(rows) >= 1
    except Exception as error:  # noqa: BLE001
        _log(f"[identity] episodes probe: {type(error).__name__}: {error}")
        return False


def _sdk_play_ok(data: Path, vid: str) -> bool:
    try:
        from desktop_sdk_player_v5 import Reader
        model = Reader(data, allow_initialize=True).read_model(str(vid))
        rows = model.get("video_list") if isinstance(model, dict) else None
        return isinstance(rows, list) and len(rows) >= 1
    except Exception as error:  # noqa: BLE001
        _log(f"[identity] sdk play probe: {type(error).__name__}: {error}")
        return False


def _clear_sdk_session(data: Path):
    for name in (
        "playback-sdk-v5.dpapi",
        "playback-sdk-v5-attempt.json",
        "playback-sdk-v5-continue.json",
        "playback-sdk-v5-pending.dpapi",
        "playback-sdk-v5.lock",
        "playback-v5-diagnostic.json",
    ):
        path = data / name
        if path.exists() and path.is_file() and not path.is_symlink():
            try:
                path.unlink()
            except OSError:
                pass


def _copy_device(src: Path, dst: Path):
    if dst.exists():
        dst.unlink()
    shutil.copy2(src, dst)
    attempt = src.with_suffix(".attempt.json")
    dst_attempt = dst.with_suffix(".attempt.json")
    if attempt.is_file():
        shutil.copy2(attempt, dst_attempt)
    elif dst_attempt.exists():
        dst_attempt.unlink()


def _ensure_catalog(data: Path, load_context, cookie_names, read_episodes, spare_path: Path) -> bool:
    catalog = data / "playback-catalog.dpapi"
    if _episodes_ok(_safe_load(catalog, load_context, cookie_names), read_episodes):
        return True

    candidates = []
    spare_ctx = _safe_load(spare_path, load_context, cookie_names)
    if spare_ctx is not None and _episodes_ok(spare_ctx, read_episodes):
        candidates.append(spare_path)

    companion = Path(os.environ.get("APPDATA", "")) / "cn.guoban.desktop-companion" / "playback-spare.dpapi"
    if companion.is_file():
        candidates.append(companion)

    for src in candidates:
        try:
            ctx = _safe_load(src, load_context, cookie_names)
            if ctx is None or not _episodes_ok(ctx, read_episodes):
                continue
            _copy_device(src, catalog)
            _log(f"[identity] catalog device from {src}")
            return True
        except OSError as error:
            _log(f"[identity] catalog copy failed: {error}")
    return _episodes_ok(_safe_load(catalog, load_context, cookie_names), read_episodes)


def _rotate_playable_spare(data: Path, ensure, device_path, load_context, cookie_names, vid: str) -> bool:
    scratch = Path(tempfile.mkdtemp(prefix="hongguo-play-spare-"))
    try:
        # SDK materials must be visible to Reader(scratch)
        sdk_src = data / "playback-sdk" / "74332"
        sdk_dst = scratch / "playback-sdk" / "74332"
        sdk_dst.mkdir(parents=True)
        for name in NEEDED_SDK:
            shutil.copy2(sdk_src / name, sdk_dst / name)

        ensure(device_path(scratch))
        if not _sdk_play_ok(scratch, vid):
            return False

        spare = device_path(data)
        # Replace only after the scratch device proved playable.
        _clear_sdk_session(data)
        _copy_device(device_path(scratch), spare)
        for name in (
            "playback-sdk-v5.dpapi",
            "playback-sdk-v5-attempt.json",
            "playback-sdk-v5-continue.json",
        ):
            src = scratch / name
            if src.is_file():
                shutil.copy2(src, data / name)
        marker = data / "playback-playable.ok"
        marker.write_text(json.dumps({"vid": str(vid)}, ensure_ascii=True), encoding="utf-8")
        _log("[identity] rotated playable spare device")
        return _safe_load(spare, load_context, cookie_names) is not None
    finally:
        shutil.rmtree(scratch, ignore_errors=True)


def _first_vid(context, read_episodes, series_id=None):
    series_id = series_id or _PROBE_SERIES
    video = read_episodes(context, series_id)
    return str(video["video_list"][0]["vid"])


def _fast_path(data: Path, out: Path):
    """身份文件与可播标记都新鲜时跳过联网探测, 直接复用缓存, 缩短启动时间。"""
    force = os.environ.get("HONGGUO_ROTATE_PLAYBACK", "").strip().lower() in {"1", "true", "yes"}
    if force:
        return None

    try:
        ttl_hours = float(os.environ.get("HONGGUO_IDENTITY_TTL_HOURS", "12").strip())
    except ValueError:
        ttl_hours = 12.0
    if ttl_hours <= 0:
        return None

    marker = data / "playback-playable.ok"
    if not (marker.is_file() and out.is_file()):
        return None

    try:
        age = time.time() - marker.stat().st_mtime
        if age < 0 or age > ttl_hours * 3600:
            return None

        identity = json.loads(out.read_text(encoding="utf-8"))
        if not isinstance(identity, dict):
            return None
        iid = str(identity.get("iid", ""))
        device_id = str(identity.get("device_id", ""))
        if not (iid.isdigit() and device_id.isdigit()):
            return None

        sdk_dir = data / "playback-sdk" / "74332"
        if not all((sdk_dir / name).is_file() and (sdk_dir / name).stat().st_size > 0 for name in NEEDED_SDK):
            return None
        if not any(path.is_file() and path.stat().st_size > 0 for path in data.glob("playback-spare*.dpapi")):
            return None
        catalog = data / "playback-catalog.dpapi"
        if not (catalog.is_file() and catalog.stat().st_size > 0):
            return None

        return {
            "ok": True,
            "iid": iid,
            "device_id": device_id,
            "catalog": True,
            "sdk": True,
            "playable": True,
            "cached": True,
        }
    except Exception as error:  # noqa: BLE001 - 缓存坏了就回退到完整准备
        _log(f"[identity] cache check failed: {type(error).__name__}: {error}")
        return None


def main():
    global _PROBE_SERIES

    if len(sys.argv) != 4:
        raise ValueError("usage: prepare_identity.py <backend> <data> <out-identity>")

    backend = Path(sys.argv[1]).resolve()
    data = Path(sys.argv[2]).resolve()
    out = Path(sys.argv[3]).resolve()
    _PROBE_SERIES = os.environ.get("HONGGUO_IDENTITY_PROBE_SERIES", "").strip() or DEFAULT_PROBE_SERIES

    data.mkdir(parents=True, exist_ok=True)
    cached = _fast_path(data, out)
    if cached is not None:
        return cached

    sys.path.insert(0, str(backend))
    sys.path.insert(0, str(backend / "phone-account-protocol"))

    from desktop_guest_device import ensure
    from desktop_spare_player import device_path
    from phone_account_device import load_context, COOKIE_NAMES
    from desktop_guest_episodes import read as read_episodes

    sdk_ready = _seed_sdk_materials(backend, data)
    if not sdk_ready:
        _log("[identity] sdk materials missing; playback may stay on empty upstream body")

    spare_path = device_path(data)
    # Keep a durable anonymous installation around for search / fallback.
    ensure(spare_path)

    catalog_ok = _ensure_catalog(data, load_context, COOKIE_NAMES, read_episodes, spare_path)
    catalog_ctx = _safe_load(data / "playback-catalog.dpapi", load_context, COOKIE_NAMES)
    spare_ctx = _safe_load(spare_path, load_context, COOKIE_NAMES)

    vid = None
    if catalog_ctx is not None:
        try:
            vid = _first_vid(catalog_ctx, read_episodes)
        except Exception as error:  # noqa: BLE001
            _log(f"[identity] catalog vid: {type(error).__name__}: {error}")
    if vid is None and spare_ctx is not None and _episodes_ok(spare_ctx, read_episodes):
        vid = _first_vid(spare_ctx, read_episodes)

    force = os.environ.get("HONGGUO_ROTATE_PLAYBACK", "").strip().lower() in {"1", "true", "yes"}
    marker = data / "playback-playable.ok"
    playable = marker.is_file() and not force
    if sdk_ready and vid and not playable:
        # Cheap trust: if the current spare already yields tracks, keep it.
        if not force and _sdk_play_ok(data, vid):
            marker.write_text(json.dumps({"vid": str(vid)}, ensure_ascii=True), encoding="utf-8")
            playable = True
        else:
            playable = _rotate_playable_spare(
                data, ensure, device_path, load_context, COOKIE_NAMES, vid
            )
            spare_ctx = _safe_load(spare_path, load_context, COOKIE_NAMES)

    context = spare_ctx or catalog_ctx
    if context is None:
        raise ValueError("guest-device-unavailable")

    params = context["params"]
    iid = str(params.get("iid", ""))
    device_id = str(params.get("device_id", ""))
    if not (iid.isdigit() and device_id.isdigit()):
        raise ValueError("invalid-device-identity")

    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(json.dumps({"iid": iid, "device_id": device_id}, ensure_ascii=True), encoding="utf-8")

    return {
        "ok": True,
        "iid": iid,
        "device_id": device_id,
        "catalog": bool(catalog_ok),
        "sdk": bool(sdk_ready),
        "playable": bool(playable),
    }


if __name__ == "__main__":
    try:
        result = main()
        sys.stdout.write(json.dumps(result, ensure_ascii=True))
    except Exception as error:  # noqa: BLE001 - 调用方只需要知道成败
        sys.stdout.write(json.dumps({"ok": False, "error": type(error).__name__}))
        sys.exit(1)
