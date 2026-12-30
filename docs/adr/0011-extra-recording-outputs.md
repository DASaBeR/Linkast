# ADR 0011: Extra Recording Outputs (Separate Quality and Vertical Canvas)

**Status:** Accepted (extends [ADR 0010](0010-d3d11-scene-compositor.md))

## Context

Streamers need two recording capabilities that single-encode `tee` muxing cannot provide:

1. **Separate recording quality:** Stream at one resolution and bitrate (for example 720p at 4500 kbps) while recording a higher- or lower-quality local MKV (for example 1080p at 12000 kbps) from the same canvas.
2. **Simultaneous vertical recording:** Record a separate 9:16 portrait canvas (for Shorts, Reels, and TikTok) built from a dedicated vertical scene while streaming a normal landscape scene.

Putting multiple outputs into a single FFmpeg process couples their lifetimes: a disk-full error, recording folder problem, or encoder session refusal on a local recording would terminate the entire FFmpeg process and drop the live stream.

---

## Decisions

| Concern | Decision | Why |
|---|---|---|
| **Process isolation** | **One FFmpeg process per extra output (`RecordingOutput`).** Each secondary recording gets its own video/audio named pipes, `D3D11OutputTarget`, and `ffmpeg.exe` process via `FfmpegArgumentBuilder.BuildSinglePipe`. | A failure on a recording (disk full, encoder session limit, broken pipe) never stops the primary live stream. When recording quality is "Same as stream", the stream's FFmpeg keeps using the zero-overhead `tee` muxer. |
| **Tick & A/V sync** | **Synchronous writes in the same render tick and audio fan-out.** All attached `D3D11OutputTarget` instances are written synchronously inside `MediaOutputScheduler.RenderSingleFrame`, and `UnifiedAudioMixer.WriteAsync` fans out the identical PCM slice to every audio sink. | Keeps one shared `LostTime` and sample timeline across all outputs without per-output frame queues or independent frame dropping that would drift audio from video. |
| **Canvas sizing & GPU scaling** | **Render main canvas at the largest output size; scale down per target.** When the main recording differs from the stream size, the main canvas renders at the larger size and `D3D11OutputTarget` scales down via an internal `D3D11SceneCompositor`. | Preserves full detail for the highest-resolution output while avoiding duplicated scene composition work. |
| **Primary vs secondary lifecycle** | **Primary failure drives reconnect; secondary failure detaches and warns.** The primary output (stream when broadcasting, main recording in record-only mode) controls session state and reconnects. A secondary output failing detaches its video target and audio sink, stops its FFmpeg, and raises `RecordingFailed`. | Keeps viewers online even if local storage or extra encoder capacity runs out. |
| **Audio mix (version 1)** | **Every output receives the same mixed audio.** Scene mutes and mixer faders apply equally to the stream and extra recordings. | Simple, deterministic A/V sync; independent per-canvas audio mixes can be added later without changing the pipe contract. |

---

## Consequences

- **Extra hardware encodes:** Each active extra output consumes an additional GPU encode session, an NV12 GPU-to-CPU readback, and an `ffmpeg.exe` process. Consumer GPUs enforce a concurrent encode session limit (surfaced via `ErrorClassifier` as `encoder.nvenc.session`). Using a software encoder (`libx264`) for multiple outputs significantly increases CPU load.
- **Width divisibility:** The GPU NV12 compute shader packs 4 luma pixels per `uint`; widths must be divisible by 4 (`SessionValidator` enforces `encoder.resolution.width4`, and 480p uses `852×480`).
- **Attempt-scoped lifetime (version 1):** Secondary recordings are started after the primary handshake and closed when the attempt ends. A network reconnect closes the current MKV files and starts new ones on the next attempt.

---

## Update: recordings that start and stop while live

The attempt-scoped version above made recording part of going live. Recordings are now separate from the stream:

| Concern | Decision | Why |
|---|---|---|
| **Start and stop** | **`ILiveRecordingControl` on the running engine.** The main and the vertical recording can each start and stop at any time; every start makes a new file, and `RecordingSaved` is raised as soon as that file is complete. | Several clips from one stream, without a restart that viewers would see. |
| **"Same as stream"** | **A copy of the stream's own encoded data (`StreamCopyRecording`), not `tee`.** The buffered output hands every FLV tag to a second FFmpeg that only repackages it, beginning at the next key frame. | `tee` outputs are fixed when FFmpeg starts. A copy costs almost nothing and can begin and end by itself. |
| **Starting without a gap** | **Queued pipes (`QueuedPipeStream`).** A recording's pictures and sound are queued while its FFmpeg starts. A picture queue that is full repeats its newest picture, so the count, and with it the sound, stays in step. | The render loop must never wait for a recording. |
| **File type** | **MP4 by default (`hybrid_fragmented` + `delay_moov`), or MKV.** The file is written in fragments and finished as an ordinary MP4 with a constant frame rate. | Video editors often refuse MKV or a variable frame rate. A file cut short by a crash still plays. |
| **Layers added while live** | **`AddLayers` and `SetStack`.** Cameras, overlays and scene backgrounds set up during the stream join it. Scene videos are decoded by FFmpeg (`LoopingVideoDecoder`) only while a canvas shows them. | A vertical scene or a new background no longer waits for the next stream. |
| **Desktop audio** | **`DesktopRest` captures every other program by itself when apps have their own fader.** | Windows can leave only one program out of its desktop capture, so each app would otherwise be heard twice. |
| **Vertical by itself** | **A session with only a vertical recording has a primary FFmpeg that encodes nothing (`SinglePipeFfmpegJob.Discard`, a 320×180 picture to `-f null`).** The main recording can then join as an extra output and leave again. | The primary output is what the session's clock and supervision hang on. This keeps both without a second encode or an unwanted file. |

A reconnect still finishes the files and starts new ones. In a session that only records, the main recording is the primary output when it was started first: stopping it ends the session, and a vertical recording started with its own button goes on in a new file.
