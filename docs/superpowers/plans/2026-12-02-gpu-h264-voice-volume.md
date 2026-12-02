# LanVoice GPU H.264 Screen Share, 1000% Peer Volume & Voice Stability Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Upgrade LanVoice screen sharing to GPU-accelerated H.264 (default 720p30, also 1080p30), raise per-user voice volume limit from 200% to 1000%, and eliminate voice micro-stutters and dropouts over Radmin VPN.

**Architecture:**
1. Raise peer voice gain clamp to `10.0f` (`1000%`) across `AudioMixer`, `VoiceClient`, `ParticipantViewItem`, and `MainWindow.xaml` without modifying stream volume or other unrelated features.
2. Stabilize voice audio by making `JitterBuffer` adaptive (3..6 target frames, max 16, silence reset threshold 15 frames, drift compensation), adding 2-frame pre-roll + 400ms hangover for VAD, removing per-frame mixer allocations on the WASAPI render thread, increasing `WasapiOut` buffer to 60ms, setting `OpusCodec.PacketLossPercent = 10`, and enlarging UDP socket buffers.
3. Add `MediaFrameKind.VideoH264` (`= 3`) with keyframe-aware `StreamRelay` caching and `MediaQueue` frame-drop recovery; implement GPU capture (`IDXGIOutputDuplication` for monitors with GDI fallback + `WindowCaptureSource` upload), GPU scaling & `BGRA -> NV12` conversion (`ID3D11VideoProcessor`), Media Foundation Hardware H.264 encode/decode (with Software H.264 MFT fallback), and update `ScreenCatalog.Presets` (default `720p · 30 к/с`) and `StreamHubWindow`.

**Tech Stack:** .NET 10 (`net10.0` / `net10.0-windows`), WPF, NAudio 3.3.0, Concentus, Vortice.Direct3D11 + Vortice.MediaFoundation, xUnit.

## Global Constraints
- Work strictly inside `D:\prog\lan\lan-voice` without modifying `D:\prog\lan\LanVoice.exe` or `D:\prog\lan\README.md`.
- Do not push to git remote (`git push`).
- Do not modify unrelated features (chat, stickers, files, discovery, stream audio volume).
- Preserve existing JPEG (`MediaFrameKind.Video = 1`) compatibility alongside `MediaFrameKind.VideoH264 = 3`.

---

### Task 1: Raise Peer Voice Volume Limit to 1000%

**Files:**
- Modify: `src/LanVoice.Core/Audio/AudioMixer.cs:15`
- Modify: `src/LanVoice.Core/Session/VoiceClient.cs:308-312`
- Modify: `src/LanVoice.App/ViewModels/MainViewModel.cs:101-116`
- Modify: `src/LanVoice.App/MainWindow.xaml:179-187`
- Test: `tests/LanVoice.Tests/Audio/AudioMixerTests.cs`
- Test: `tests/LanVoice.Tests/Session/LoopbackSessionTests.cs`
- Test: `tests/LanVoice.App.Tests/ReconnectAndDiscoveryTests.cs`

- [ ] **Step 1: Write failing tests for 1000% (`10.0f`) volume in `AudioMixerTests`, `LoopbackSessionTests`, and `ReconnectAndDiscoveryTests`**
  - `AudioMixerTests.MixInto_AllowsUpTo1000PercentGainAndSoftLimits`: input with `0.2f` at volume `10.0f` produces soft-limited peak `> 0.8f` and `< 1.0f` (fails while clamped at `2.0f` which yields `0.4f`).
  - `LoopbackSessionTests.SetPeerVolume_AllowsUpTo10xGain`: calls `SetPeerVolume(peerId, 10f)` and asserts `Snapshot.Volume == 10f` (fails while clamped at `2f`).
  - `ReconnectAndDiscoveryTests` / `ParticipantViewItem`: setting `VolumePercent = 1000f` retains `1000f` and `VolumeLabel == "1000%"` (fails while clamped at `200f`).
- [ ] **Step 2: Run targeted tests to verify RED**
- [ ] **Step 3: Implement 10x (`1000%`) clamp updates**
  - `AudioMixer.cs`: `Math.Clamp(inputs[p].Volume, 0f, 10f)`
  - `VoiceClient.cs`: `Math.Clamp(volume, 0f, 10f)`
  - `MainViewModel.cs`: `Math.Clamp(value, 0f, 1000f)`
  - `MainWindow.xaml`: `<Slider Minimum="0" Maximum="1000" .../>` and `Width="48"` on `VolumeLabel` column.
- [ ] **Step 4: Run tests to verify GREEN**

---

### Task 2: Fix Voice Micro-Stutters and Dropouts (JitterBuffer, VAD Pre-roll, WASAPI, Opus, UDP)

**Files:**
- Modify: `src/LanVoice.Core/Audio/JitterBuffer.cs`
- Modify: `src/LanVoice.Core/Audio/VoiceActivityDetector.cs`
- Modify: `src/LanVoice.Core/Audio/OpusCodec.cs`
- Modify: `src/LanVoice.Core/Session/VoiceClient.cs`
- Modify: `src/LanVoice.Core/Session/RoomServer.cs`
- Modify: `src/LanVoice.App/Audio/WasapiAudioEngine.cs`
- Test: `tests/LanVoice.Tests/Audio/JitterBufferTests.cs`
- Test: `tests/LanVoice.Tests/Session/LoopbackSessionTests.cs`

- [ ] **Step 1: Write failing tests for adaptive jitter tolerance, short pause continuity, and VAD pre-roll**
  - In `JitterBufferTests.cs`: verify a 120ms burst / 8-frame pause does NOT reset to `Buffering` prematurely (threshold 15 missing frames = 300ms), verify `maxFrames` default allows 16 frames, and verify sequence wraparound + adaptive target behavior.
  - In `LoopbackSessionTests.cs`: verify 2-frame pre-roll captures low-level frames immediately preceding a speech onset above VAD threshold.
- [ ] **Step 2: Run targeted tests to verify RED**
- [ ] **Step 3: Implement voice stability improvements**
  - `JitterBuffer.cs`: defaults `prebufferFrames = 3, maxFrames = 16`, adaptive target depth `3..6` on late arrivals / underflow, `consecutiveMissing >= 15` before reset to `Buffering`, gentle drift trim when buffered frames stay persistently above target + 3, uint sequence comparison helper.
  - `VoiceActivityDetector.cs`: default `hangoverFrames = 20` (400ms).
  - `OpusCodec.cs`: `PacketLossPercent = 10`.
  - `VoiceClient.cs`: pre-allocate reusable `_mixInputs` list for `ReadMixedOutputFrame`, add 2-frame pre-roll ring buffer for VAD transitions in `SubmitCaptureFrame`, enlarge UDP `ReceiveBufferSize` / `SendBufferSize` (`256 * 1024`).
  - `RoomServer.cs`: enlarge UDP `ReceiveBufferSize` / `SendBufferSize` (`256 * 1024`).
  - `WasapiAudioEngine.cs`: `WasapiOut(..., latency: 60)` and generous capture buffer retention.
- [ ] **Step 4: Run all `LanVoice.Tests` and `LanVoice.App.Tests` to verify GREEN**

---

### Task 3: H.264 Transport Framing, Keyframe-Aware Relay & Frame-Drop Recovery

**Files:**
- Modify: `src/LanVoice.Core/Protocol/ControlMessages.cs`
- Modify: `src/LanVoice.Core/Protocol/MediaQueue.cs`
- Modify: `src/LanVoice.Core/Session/RoomServer.Data.cs`
- Modify: `src/LanVoice.Core/Session/VoiceClient.Data.cs`
- Test: `tests/LanVoice.Tests/Protocol/ProtocolSerializationTests.cs`
- Test: `tests/LanVoice.Tests/Session/ChatV3AndMediaTests.cs`

- [ ] **Step 1: Write failing tests for `MediaFrameKind.VideoH264` (`= 3`), keyframe caching in `StreamRelay`, and `MediaQueue` P-frame drop recovery**
  - `ProtocolSerializationTests`: `MediaFrame.TryGetKind` recognizes `VideoH264 = 3`, `H264FramePayload.Wrap(isKeyframe, nalBytes)` / `TryUnwrap` round-trips.
  - `ChatV3AndMediaTests`: late-joining viewer receives the cached **keyframe** even after subsequent delta frames were published.
  - `MediaQueue`: when multiple H.264 delta frames arrive before consumption, keyframes are preserved / delta drops mark stream for next keyframe instead of corrupting order.
- [ ] **Step 2: Run targeted tests to verify RED**
- [ ] **Step 3: Implement `VideoH264` framing, `MediaQueue` H.264 queue semantics, `StreamRelay` keyframe cache, and `VoiceClient.Data` callbacks**
- [ ] **Step 4: Run tests to verify GREEN**

---

### Task 4: GPU Capture (DXGI + D3D11), Media Foundation Hardware H.264 Encoder & Decoder, Presets & Viewer

**Files:**
- Modify: `src/LanVoice.App/LanVoice.App.csproj` (add `Vortice.Direct3D11`, `Vortice.MediaFoundation`)
- Create: `src/LanVoice.App/Sharing/H264VideoCodec.cs` (Media Foundation H.264 Hardware/Software Encoder & Decoder + D3D11 `VideoProcessor` BGRA <-> NV12 scaling)
- Create: `src/LanVoice.App/Sharing/DxgiScreenCapturer.cs` (DXGI Desktop Duplication monitor capture with cursor overlay & GDI fallback)
- Modify: `src/LanVoice.App/Sharing/ScreenCapture.cs` (`ScreenCatalog.Presets`: `720p · 30 к/с` default, `1080p · 30 к/с`, `480p · 30 к/с`, `Оригинал · 15 к/с`)
- Modify: `src/LanVoice.App/Sharing/CaptureSources.cs` (use DXGI capture when available with automatic fallback to GDI)
- Modify: `src/LanVoice.App/Sharing/ScreenShareController.cs` (encode H.264 GPU pipeline + keyframe cadence + JPEG fallback if needed)
- Modify: `src/LanVoice.App/Views/StreamHubWindow.xaml.cs` (decode `VideoH264` via `H264Decoder` into `WriteableBitmap`, keep JPEG path)
- Test: `tests/LanVoice.App.Tests/H264CodecTests.cs`
- Test: `tests/LanVoice.App.Tests/MediaUiTests.cs`

- [ ] **Step 1: Write failing tests for `H264Encoder` + `H264Decoder` roundtrip at 720p and 1080p and preset defaults (`720p · 30 к/с` at index 0, `1080p · 30 к/с` present)**
- [ ] **Step 2: Run targeted test to verify RED**
- [ ] **Step 3: Implement `H264VideoCodec.cs`, `DxgiScreenCapturer.cs`, update `ScreenCapture.cs`, `CaptureSources.cs`, `ScreenShareController.cs`, and `StreamHubWindow.xaml.cs`**
- [ ] **Step 4: Run all tests (`dotnet test LanVoice.sln`) to verify GREEN**

---

### Task 5: Full Verification & Release Single-File Publish

- [ ] **Step 1: Run full solution test suite `dotnet test D:\prog\lan\lan-voice\LanVoice.sln`**
- [ ] **Step 2: Publish `LanVoice.exe` using `dotnet publish src/LanVoice.App/LanVoice.App.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist/LanVoice`**
- [ ] **Step 3: Verify `git status` shows local clean changes only (no push) and `D:\prog\lan\LanVoice.exe` / `D:\prog\lan\README.md` are untouched.**
