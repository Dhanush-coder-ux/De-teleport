# RemoteX WAN streaming diagnostic

## Result

The supplied session telemetry describes a poorly performing stream. The repository confirms defects in quality negotiation, reference-frame recovery, telemetry and GPU capture-buffer ownership. Local host and viewer measurements identified a capture-to-encoder delay that fell substantially after the GPU fix. The isolated UDP simulation below reproduced stalls under a measured bandwidth constraint. The exact cause of the original session's 4.6 FPS remains unverified on the original endpoints.

The investigation used the metrics transcribed in the request. The view reported Microsoft H.264 Video Decoder MFT, so the figures are consistent with the viewer side. ICE Connected/Complete and a host-to-server-reflexive UDP candidate describe the nominated route. They give no throughput, buffering, or recovery guarantee.

## Isolated slow-link simulation

Both real RemoteX peers ran on one Windows machine. The test fixture feeds a deterministic 1920×1080 desktop image with a scrolling document and animated graph at 30 FPS. It replaces the Windows display capture source so the same motion repeats at each resolution. Media Foundation encoding and decoding, RTP fragmentation/reassembly, RTCP, and DTLS-SRTP remain in the path. The receiver measures decoder output and does not submit a desktop bitmap in this fixture.

The harness rewrites its test ICE candidates to a local UDP relay that forwards encrypted datagrams between the peers. The baseline adds 3 ms per direction. The constrained phase caps host-to-viewer UDP traffic at 750 kbps, charges IPv4 and UDP overhead, drops datagrams when the link queue exceeds 150 ms, and adds 45–55 ms propagation per direction. The reverse link keeps the delay and has no rate cap. The restored phase returns to the baseline profile. The peers' logs distinguish measured payload throughput from the emulator's wire budget. The capture-to-decoder measure matches a source frame barcode in the decoded image on a shared monotonic clock. It excludes display submission and scan-out.

The original simulation reproduced a 7.32-second decoded-frame gap at 1080p after the rate cap took effect. The host continued sending around 4.6 Mbps of video payload while the viewer reconstructed no frames in one sampled window. The viewer had recorded more than 1,200 RTP sequence gaps by then. The original 720p baseline averaged 14.2 decoded FPS even without relay loss. Host timings placed the 720p bottleneck in CPU preprocessing, with managed BGRA resizing alone taking about 39–41 ms even after the stream had scaled down.

The Windows CPU path now scales while converting BGRA to NV12 and computes horizontal sampling coordinates once per frame. The viewer reports delivered RTP payload and a recent sequence-gap estimate each second. The host compares these with its sent rate, so severe oversubscription can trigger a smaller frame size, lower FPS and a lower encoder target without waiting on a periodic RTCP report. Recent sequence gaps can include reordered packets, so the fast cut also requires measured delivery to fall substantially below the send rate. The receiver discards damaged and dependent access units after a gap until a clean IDR is available. Under a low encoder target the sender spaces H.264 RTP fragments, uses the negotiated SIPSorcery DTLS-SRTP send path, and skips source frames before encoding while a large paced access unit is in flight.

| Selected quality | Unconstrained decoded FPS | 750 kbps decoded FPS across the full phase | 750 kbps steady tail | Longest gap after the link was capped | 750 kbps p95 capture-to-decode |
| --- | ---: | ---: | --- | ---: | ---: |
| 720p / 30 FPS | 30.4 | 12.7 | 640×360 at approximately 13–15 FPS | 2.65 s | 254 ms |
| 1080p / 30 FPS | 30.4 on repeat, 17.2 in the first paced run | 12.3 in both paced runs | 640×360 at approximately 13–15 FPS | 2.93–3.39 s | 294–295 ms |

The 720p encoder call was 15–16 ms in the paced run's baseline, and there was no packet loss. During the slower 1080p baseline, the host received 30 capture frames per second and encoder calls rose to 45–71 ms in individual samples. The viewer's decode queue accumulated up to three access units and the relay dropped zero datagrams. The trace places the variability in local media processing, and the two peers share the same workstation. Low-rate pacing was inactive in that baseline. On the 1080p repeat, encoder calls were approximately 20–25 ms with an empty viewer decode queue, and p95 capture-to-decoder latency was 118 ms. The 720p baseline p95 was 94 ms.

With pacing, the relay stopped dropping datagrams after about three seconds in the 720p and 1080p runs. Before pacing, the same optimized build's relay counts continued increasing late into the constrained phase. The 1080p stall fell from 7.32 seconds in the original trace to 3.39 seconds with the fixes. In the original 720p trace the host's slow scaler already constrained output and the relay dropped no datagrams. The new 720p trace starts from a real 30 FPS and higher send rate, so its initial freeze and the original 720p gap are different load cases. The paced run reached 960×540 at about 20 FPS near the end of the 12-second recovery window. Full-quality recovery was outside that window.

To repeat the experiment, build the x64 native DLL before running `dotnet test tests/integration/RemoteX.IntegrationTests.csproj --filter FullyQualifiedName~SimulatedWanStreamingTests`. Set `REMOTEX_WAN_LOG_DIR` to retain per-run `host` and `viewer` logs in a chosen directory. The default is `RemoteX_WanLab` inside the user's temporary directory.

### Faster recovery when the cap takes effect

The paced traces showed that the sender could still spend several seconds at an unsustainable setting while the receiver was waiting for a usable IDR. The ordinary one-second telemetry interval included the clean portion before the bandwidth change, which inflated the initial delivery estimate and led to intermediate bitrate or resolution steps.

The viewer now also checks 200 ms RTP delivery samples. A high gap rate across enough packets sends a rate-limited notice over the existing unordered, non-retransmitting WebRTC channel. The host applies the notice immediately on its serialized quality-change path. For a severe loss at low measured throughput it switches directly to the smaller encoder configuration, discards queued frames from the previous prediction chain, and requests an IDR at the new size. The periodic RTCP and viewer feedback paths continue to handle normal adaptation and interoperability with older peers.

| Selected quality | Longest decoded-frame gap before → after | Host fallback applied after cap | First fallback frame decoded after cap | Relay drops before → after |
| --- | ---: | ---: | ---: | ---: |
| 720p / 30 FPS | 2,654 → 1,284 ms | 952 ms | 1,488 ms | 255 → 125 |
| 1080p / 30 FPS | 3,394 → 1,528 ms | 1,035 ms | 1,557 ms | 685 → 245 |

The matched host logs show a single initial step to 640×360 at 15 FPS. The host applied a 382 kbps encoder target after the 720p collapse and a 405 kbps target after the 1080p collapse. The viewer logs show 30.3 and 30.1 decoded FPS respectively before the cap, and 13.3 and 13.4 FPS across the whole constrained phase, including recovery. Capture-to-decoder p95 under the cap was 287 ms at 720p and 269 ms at 1080p for successfully decoded frames. That percentile excludes intervals with no decoded output, which are measured by the longest-frame-gap column. The abrupt drop still causes a brief interruption. The regression test checks a maximum of 2.25 seconds for both the first decoded fallback frame and the longest decoded-frame gap on this fixture.

A second run passed the regression limits for both resolutions. At 720p the host applied fallback at 1,103 ms and the viewer decoded its first smaller frame at 1,614 ms, with a 1,365 ms longest gap. At 1080p those values were 924 ms, 1,457 ms and 1,420 ms. Both sustained 13.3 decoded FPS across the constrained phase on the repeat. Direct DTLS-SRTP negotiation and control RTT checks passed alongside both runs.

### Sub-second recovery at 750 kbps

Pre-initializing the small recovery encoder reduced the host's measured switch to 4–6 ms in the first follow-up run. The viewer still took 1.55–1.59 seconds from the start of throttling to decode the first smaller frame. That run isolated a separate receiver-side problem. The receive path treated a sequence gap immediately before a new H.264 access unit as damage to that new unit. During fallback the missing packets could belong to the old resolution, causing the receiver to discard the first usable keyframe and wait for another one.

The receiver now recognizes a new access unit beginning at an SPS or access-unit delimiter. It still rejects an access unit with missing packets inside it and waits for an intact IDR before delivering dependent frames. The host also prepares one matching low-resolution encoder in the background and switches to it on severe congestion. Viewer feedback can use a 100 ms sample for a severe burst. This keeps the urgent decision independent of the regular feedback cadence. The existing paced RTP sender carries the new keyframe over the authenticated connection.

| Moving-desktop profile | Prior longest decoded-frame gap | Longest gap after the boundary fix | First smaller frame after cap | Host-sent IDR admitted by viewer |
| --- | ---: | ---: | ---: | --- |
| 720p / 30 FPS | 1,284–1,365 ms | 608 ms | 852 ms | RTP timestamp 832230 |
| 1080p / 30 FPS | 1,420–1,528 ms | 750 ms | 777 ms | RTP timestamp 851583 |

In the 720p trace, the host switched about 483 ms after the cap. The viewer admitted the first matching IDR at 816 ms and decoded the first smaller frame at 852 ms. In the 1080p trace, those times were 423 ms, 760 ms and 777 ms. Both runs averaged 30.4 decoded FPS before the cap and 13.9 decoded FPS across the constrained phase. These figures cover the isolated capture-to-decode test. The sub-second criterion checks the longest decoded-frame gap while the cap is active, including the initial bandwidth drop.

Both profiles passed the repeat with the one-second limit enforced. The 720p profile recorded a 669 ms longest gap and decoded its first smaller frame 861 ms after the cap. The 1080p profile recorded a 739 ms longest gap and decoded its first smaller frame after 748 ms. The sender and viewer logs matched the first recovery IDR in both repeats (RTP timestamps 842844 and 827753 respectively). Direct DTLS-SRTP negotiation and control RTT also passed. The `.trx` results and paired endpoint logs include the earlier 1.3–1.5 second runs, the standby-only run, and both runs with the boundary fix.

### Recovery after the drop to 750 kbps

In the earlier repeat traces, the viewer sent its first urgent notice 394 ms after the 750 kbps cap for 720p and 332 ms for 1080p. The standby switch itself took 0–4 ms. Most of the remaining gap was waiting for enough RTP loss to report congestion, then encoding, pacing and delivering the replacement keyframe.

The first early-warning trial passed at both resolutions, at 392 ms for 720p and 354 ms for 1080p. A repeat with the 480×270 fallback exposed a 547 ms gap at 1080p. The first recovery frame had already aged 160 ms by RTP submission. Priming the standby Media Foundation encoder cut the frame age to 7 ms in the next 1080p trace, but the viewer still took 159 ms to admit the frame after the host finished sending it through the backlogged relay. That trial recorded a 540 ms gap. An earlier 320×180 trial without a drain interval lost the first recovery keyframe on the 1080p path.

The viewer now detects a sustained slowdown within a single H.264 access unit after at least 24 ms, two spaced packet intervals and 2,200 payload bytes at low throughput. This can detect queue buildup before sequence gaps. The host accepts the early signal while sending above its low-rate pacing threshold. The existing gap-based feedback remains available once the host is pacing. For a severe bandwidth cut on a stream that started at 720p or 1080p, the host switches to a primed 320×180 encoder at 15 FPS. It discards old queued access units, gives the network queue 55 ms from the switch to start draining, and sends the smaller independently decodable frame through the RTP pacer. The warm-up sample stays local to the encoder.

| Starting quality | Viewer notice | Host switches | Host finishes IDR | Viewer admits matching IDR | First fallback decoded | Longest gap, prior repeat → first compact run |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 720p / 30 FPS | 184 ms | 264 ms | 382 ms | 550 ms (RTP 814244) | 565 ms | 669 → 260 ms |
| 1080p / 30 FPS | 111 ms | 181 ms | 293 ms | 462 ms (RTP 804382) | 480 ms | 739 → 269 ms |

Stage times use the cap start as zero and come from the paired host and viewer logs and the decoded-frame callback. On this run, the host sent IDRs of 6,530 and 6,214 bytes, compared with 9,893 bytes for both profiles in the previous repeat. Capture-to-sender age at IDR submission was 3 and 5 ms. The longest stage after submission still included the outbound relay backlog and propagation, with 168–169 ms from the host’s final IDR packet to viewer admission. The viewer took a further 15–18 ms to decode the first smaller frame. The relay dropped 21 and 37 datagrams, down from 106 and 220 in the previous repeat.

| Starting quality | Repeat viewer notice | Repeat host switch | Repeat IDR sent | Repeat IDR admitted | Repeat fallback decoded | Repeat longest gap |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 720p / 30 FPS | 88 ms | 168 ms | 271 ms | 456 ms (RTP 802209) | 478 ms | 334 ms |
| 1080p / 30 FPS | 141 ms | 213 ms | 326 ms | 490 ms (RTP 807352) | 511 ms | 473 ms |

Both runs passed the strict gate. Across the four cases, the viewer averaged 30.2–30.3 decoded FPS before the cap and 13.9–14.2 FPS with the cap active. The 1080p repeat had the smallest margin at 27 ms. Its final IDR packet took 164 ms to reach admission, followed by 21 ms to the decoded frame. The 720p repeat took 185 ms to reach admission, followed by 22 ms to decode.

Frames already on the wire can continue decoding during the transition, so cap-to-fallback time can exceed the freeze. The regression enforces a strict 500 ms limit on the longest decoded-frame gap under the cap, including any trailing interval with no decoded output. It also verifies that the first smaller decoded frame carries the timestamp barcode from the live moving-desktop fixture. The isolated Windows test covers encrypted RTP and decoding. It excludes display presentation and physical WAN routing. It uses the existing x64 native DLL with updated managed recovery logic.

Removing the cap exercises a separate quality ramp. The longest decoded-frame gaps during that phase were 587 and 949 ms in the two 720p runs and 414 and 535 ms in the 1080p runs. In the 949 ms case, the host spent 498 ms switching to a cold 960×540 encoder, and the first IDR was already 703 ms old at RTP submission.

### Live 1920×1200 desktop on TURN

The December 8 host trace matches the 1920×1200 monitor and 576×360 fallback in the viewer screenshot. At full 720p quality the encoder produced 1152×720, preserving the source's 16:10 aspect ratio. At about 21:25 IST, a 1,393 ms control RTT sample triggered a cut to 864×540 at 20 FPS, followed by 576×360 at 15 FPS on the next severe decision. The cold encoder transitions took 521 and 399 ms. The first frames from those encoders were already 533 and 430 ms old by RTP submission.

The host then recorded windows with zero capture frames and zero RTP output. At 21:25:23 the cumulative RTP packet count was unchanged from the preceding sample. Other windows had new capture and RTP output at the lower adaptive rate. The viewer screenshot's 0 FPS and 0 kbps describe one sample. The host trace does not establish why every idle or stalled viewer window occurred.

After sparse desktop updates, viewer feedback reported 490.8 and 616.5 ms of jitter with zero measured loss and no current delivery-rate estimate. The controller treated both samples as severe congestion and cut the target to 250 kbps. The RTP jitter estimator now starts a new sample after a long receive interval or RTP timestamp step. The host also leaves sparse samples out of jitter-driven bitrate decisions. TURN quality recovery requires decoded video and outgoing media, and raises resolution one step at a time. Automatic size changes prepare and prime the replacement off the encode lock while the old encoder continues streaming. The viewer's headline telemetry now shows rendered FPS and incoming RTP payload bitrate, so a missing complete frame can be distinguished from missing input packets.

The final isolated checks passed for idle-to-motion, 720p and 1080p at 750 kbps, and direct DTLS-SRTP negotiation. The idle test allowed one update after 8.5 seconds without capture and observed no jitter spike. The 720p and 1080p traces recorded 317 and 448 ms longest decoded-frame gaps under the cap. An earlier 1080p run recorded 510 ms. With the cap removed, the final traces recorded 215 and 274 ms gaps, compared with 949 and 535 ms on the preceding compact repeat. During the final 720p quality increase, the replacement took 759 ms to prepare off the encode lock. The viewer continued to receive frames from the old encoder during preparation. The first new keyframe was 74 ms old at RTP submission. The desktop build and 85 unit tests passed. The screenshot's live TURN route still needs a verification run with fresh logs from both endpoints.

### High Quality at 1080p and 60 FPS

The latest direct-UDP viewer trace received 1366×768 video. One sample reached 7.9 Mbps and 48.2 rendered FPS with no counted RTP gaps. The negotiated display profile stays within the source monitor's pixels. A larger viewer window scales the image on screen.

The repeatable 1920×1080 motion fixture exposed a separate bottleneck on a clean link. The original host captured around 62 FPS but averaged 21.8 ms per encoder call. The viewer accumulated decoder drops and the controller repeatedly cut both frame rate and bitrate despite zero RTP gaps. The native x64 encode and decode conversions now use SSE2 for same-size BGRA ↔ NV12, with the same integer rounding and scalar handling for short rows. Local processing pressure steps frame rate down while preserving bitrate and resolution. Sustained throughput is required before raising frame rate again.

| 1080p High Quality, requested 60 FPS | Before | Updated |
| --- | ---: | ---: |
| Average decoded FPS | 29.8 | 62.3 |
| Mean viewer video payload across ten samples | 5.31 Mbps | 8.45 Mbps |
| Mean host encoder-call time across ten samples | 21.8 ms | 10.1 ms |
| Capture-to-decode p95 | 190 ms | 68 ms |
| Longest decoded-frame gap | 159 ms | 48 ms |
| Counted RTP gaps and relay drops | 0 | 0 |

The 10-second measurement uses a 16 ms Windows fixture timer and excludes rendering. The viewer's cumulative decoder-drop count stayed at seven throughout the updated measurement. Those drops occurred before the window. The repeat averaged 62.4 decoded FPS with zero counted RTP gaps and relay drops, a 34 ms longest gap, and a 58 ms capture-to-decode p95. The separate 750 kbps drops at the 30 FPS starting profiles still recovered within 331 ms at 720p and 323 ms at 1080p. A pixel comparison verified both optimized conversions against the scalar results on 152 padded images, including 1366- and 1920-pixel rows. The Media Foundation hardware and software codec round trip, direct DTLS-SRTP, and all 86 unit tests passed.

## Native build and measured GPU fix

The current x64 DLL at `engines/RemoteX.Native/runtimes/win-x64/native/RemoteX.Native.dll` was built with MSVC and Microsoft Windows SDK C++ packages version `10.0.26100.7705`. It includes the fused scaler and the updated color conversion and has SHA-256 `74A87213A125847D358933CD8CA988988721820DA66A7B337F04CF6F4BC92206`. The local integration measurements below used the earlier GPU-fix DLL.

The defect is in the shared D3D11 texture handoff. The encoder previously returned a capture slot to producer key 0 before managed code finished with the frame. A new frame could then be published on the same slot, and cleanup for the old frame could recycle the new one. Also, `SUCCEEDED` and `FAILED` tests treated DXGI's positive `WAIT_TIMEOUT` and `WAIT_ABANDONED` statuses as acquisition, which can permit a copy or release without owning the surface. The producer now publishes only after a successful acquire and release. The encoder leaves the capture slot reserved until the frame owner recycles it. Encoder-side waits are limited to 5 ms per acquire, and capture recreates an abandoned ring. [Microsoft IDXGIKeyedMutex return values](https://learn.microsoft.com/en-us/windows/desktop/api/dxgi/nf-dxgi-idxgikeyedmutex-acquiresync)

The measurements below come from the authenticated live Windows capture-to-decode integration tests. Host and viewer ran on the same PC with an Intel Quick Sync encoder. The source was a live desktop with uncontrolled motion. Each decoded FPS value covers roughly 3.1 seconds. The capture and encode timing columns are rolling snapshots taken at the end of the run. The tests do not include Avalonia presentation.

| Quality at 30 FPS | Build | Host capture-to-encode | Host encoder call | Viewer decoded FPS | Decoded size |
| --- | --- | ---: | ---: | ---: | --- |
| 720p | Before GPU fix | 50.1 ms | 41.5 ms | 26.4 | 1152×720 |
| 720p | After GPU fix, two runs | 0.3 ms | 7.3–7.6 ms | 15.9–19.2 | 1152×720 |
| 1080p | Before GPU fix | 65.5 ms | 59.2 ms | 19.3 | 1728×1080 |
| 1080p | After GPU fix, two runs | 0.3–0.4 ms | 8.9–9.5 ms | 15.3–20.4 | 1728×1080 |

The fix reduced the measured host wait and encoder-call time in both repeated cases. Throughput is still below 30 FPS, and the uncontrolled desktop workload prevents a firm before/after FPS comparison. After the fix, the final host snapshots showed capture at 19–24 FPS, RTP send tracking encoder output, and an empty encode queue. The 1080p viewer's final decode-call time was 22.2–25.7 ms, with five decoder drops in one run. The host's capture cadence limited the observed final snapshots. A repeatable motion source is needed to distinguish desktop update cadence from capture throttling and intermittent decoder or receive stalls. The original WAN and weak-link delay remain unmeasured.

Live LAN authentication succeeded when the test runner had access to the Windows desktop and certificate credentials. Codec round-trip, direct DTLS-SRTP with measured RTT on both peers, and the viewer-initiated 720p → 1080p → 720p transition passed with the new DLL. Each quality had one pass and one miss against the integration test's 16 decoded FPS minimum in the repeated post-fix runs. The 17 streaming unit cases passed, including congestion fallback under synthetic telemetry. There was no rate-limited media link in that unit test.

## Pipeline and measurement boundaries

| Stage | Execution path | Use these measurements |
| --- | --- | --- |
| Capture | `WindowsScreenCaptureSession` uses Windows Graphics Capture with DXGI Desktop Duplication fallback. Capture is driven by desktop updates and capped at the requested rate. The GPU callback delivers a D3D11 texture. The CPU path reads BGRA pixels back and dispatches pooled frames. | Source monitor pixels, delivered capture FPS, capture drops. Use continuous motion when measuring throughput. An idle desktop may legitimately produce fewer frames. |
| Preprocessing | The GPU path uses a D3D11 video processor for resize and BGRA-to-NV12, with a staging readback and CPU conversion fallback. The CPU path clones capture buffers into a two-frame latest-first queue, scales BGRA, and passes it to native BGRA-to-NV12 conversion. | Capture-to-encode queue age, CPU scaling time, encode input FPS. The GPU resize and conversion remain included in encoder-call time. |
| Encoding | Windows Media Foundation H.264 uses hardware when available and falls back to software. Native encoder callbacks produce Annex B access units. The configured output preserves the monitor aspect ratio and fits the quality bounds. | Configured output dimensions, requested bitrate, encoder-accepted bitrate, encoder input/output FPS, encoder-call time and queue drops. Encoder-call timing includes work around the MFT and can include waiting for asynchronous output. |
| Transmission | A bounded two-frame sender queue feeds H.264 RTP packetization and SIPSorcery DTLS-SRTP. ICE selects direct UDP or TURN. The sender paces RTP fragments at low encoder targets. | Sender queue depth and wait, sender access units per second, RTP packet count, H.264 payload kbps, RTCP reception and recovery feedback. The sender packet count is a local RTP-stack counter. |
| Reception and decoding | SIPSorcery reconstructs H.264 access units. The viewer hands them to the Windows Media Foundation decoder. It converts NV12 output to BGRA and supplies visible video dimensions. | Reconstructed access units per second, decoder inputs and outputs per second, queue age, decode-call time, receiver-report loss and packet sequence gaps. The queue retains up to four access units. |
| Rendering | The desktop copies the decoded image into a single replaceable pending frame and submits a `WriteableBitmap` on the Avalonia UI thread. The viewport may scale that bitmap. | Bitmap submissions per second, bitmap pixels, render drops, blit time, and reconstructed access unit to bitmap submission. Physical presentation and scan-out are beyond this measurement boundary. |

## Interpretation of the reported metrics

| Reported value | Finding |
| --- | --- |
| 4.6 FPS against a 30 FPS target | The old headline used the last render FPS when positive, otherwise decoded FPS. The render window advanced only when a frame presented, so it could retain a stale value during a stall. The target was a cap. The screenshot alone cannot attribute 4.6 to capture, encode, transport, decode, or render. The new headline counts bitmap submissions over each sample window, including zero during a stall. |
| 720p selected and 1728×1080 received | The viewer originally showed its saved choice while the host started from an independent preference. The viewer sent a quality request only on Apply while the control channel was open. A 1728×1080 source constrained to 720p would produce 1152×720 with the current resolver. The reported 1728×1080 is compatible with a native-size or 1080p stream. Which settings that host applied requires its session log. The viewer now sends the desired preference when the control channel opens, including an earlier pending change. |
| 293 kbps | On the viewer this was `8 × reconstructed H.264 bytes / elapsed seconds / 1000`. Incomplete access units and network headers were excluded, and the value depended on scene changes and frame throughput. The original controller's 720p/30 bitrate floors were 750–1000 kbps across presets. The displayed 293 kbps was measured payload throughput and supplied no evidence that congestion control selected 293 kbps. Compare encoder target, encoder-accepted target, sent payload and reconstructed payload in the same motion interval. |
| 144.7 ms jitter | The old viewer smoothed variation between complete-frame callback intervals and differences in 90 kHz RTP timestamps. Variable capture cadence, the sender's timestamp duration semantics, packet bursts, reassembly and receiver scheduling could all contribute. The unit conversion is 90 RTP ticks per millisecond. The new calculation uses monotonic intervals at the RTP packet callback, handles timestamp wrap, and has an unavailable state. That callback is inside the receive stack and its timing includes host timestamp variation and receiver scheduling. A two-endpoint packet trace is needed to quantify WAN contribution. |
| 0% packet loss | The old estimate defaulted to zero and skipped updates in sparse windows. Pre-RTP frame drops leave no RTP sequence gap. The viewer now shows loss when a fresh RTCP video reception report exists, with observed sequence gaps and decoder/sender drops counted separately. A gap can include reordering. |
| 0 ms RTT | The old value started at zero and was populated only after a control DataChannel ping/pong. An open ICE route did not guarantee an open control channel or a returned probe. The new RTT uses the sender's own monotonic clock, matches the outstanding probe, invalidates stale samples and displays unavailable until a valid sample exists. It measures control-channel RTT, including any SCTP queuing. |
| 17.7 ms “E2E” | The old viewer added half the control RTT to decode queue wait, decode time and bitmap work. With RTT unavailable the calculation included zero network time. It missed host capture, preprocessing, encoding, sender queuing and actual presentation. The HUD now measures reconstructed access unit to bitmap submission using the matching decoded sample on the viewer's clock. True cross-machine capture-to-display latency requires correlated capture and presentation timestamps with known clock error, or an optical test. |

## Confirmed failure mechanisms and fixes

- **Broken prediction chain.** The old sender could drop a pending P-frame and then assign continuous RTP sequence numbers to dependent frames. A decoder can glitch while the packet-loss counter stays at zero. The sender now clears the unsent prediction chain and resumes with an IDR. On decoder queue overflow the viewer discards stale access units and resumes from an IDR as well. A long RTP timestamp interval by itself no longer requests a keyframe.
- **Quality and fallback.** Viewer startup and pending changes propagate over the approved session's reliable control channel. Host telemetry serializes adaptation with user and monitor changes. The host applies the complete adaptive decision, including the previously ignored scale. Under sustained congestion 720p can step down to 75% of the 720p bounds at a 20 FPS capture limit, then 50% at 15 FPS and a 250 kbps encoder target floor. Recovery has hysteresis. Actual FPS and payload throughput depend on the source, codec, and link.
- **Encoder observability.** The managed encoder updates its reported bitrate only when the native update succeeds. The native change returns unsupported when live bitrate control is missing. A substantial rejected decrease can trigger a rate-limited encoder recreation with the lower target. Sample timestamps survive delayed encoder callbacks and encoder recreation. Access units with different sample times are kept separate. Viewer processing latency is associated with the decoded sample returned by the MFT.

## RTCP, congestion control, and pacing

- The viewer sends throttled NACKs for eligible RTP sequence gaps and requests IDRs over RTCP PLI, with the existing reliable-channel recovery signal. The host records NACK and PLI/FIR receipt and responds to picture-loss feedback or to accumulated NACKs with an IDR. The RemoteX path has no RTP packet-history retransmission or negotiated RTX track. Counting NACKs cannot establish that a lost packet was recovered.
- The application uses an additive-increase/multiplicative-decrease heuristic driven by current RTP delivery, loss, relative RTT, receiver packet timing and queue/decoder pressure. The sender's low-rate path uses an estimated wire budget and preserves the access unit's RTP timestamp across fragments. It relies on the existing SIPSorcery DTLS-SRTP and ICE/TURN path for delivery.
- SIPSorcery 10.0.17 applies the passed RTP duration after packetizing the current access unit on the standard path. The paced sender writes explicit RTP timestamps from the host's monotonic capture timeline. The receiver checks gaps on the RTP callback that follows reconstruction. [SIPSorcery 10.0.17 H.264 packetizer and callback order](https://github.com/sipsorcery-org/sipsorcery/blob/v10.0.17/src/SIPSorcery/net/RTP/Streams/VideoStream.cs)

## Two-computer WAN validation

Build the same revision, including the native DLL, on both Windows endpoints. Use two different internet connections and approve the session on the host. Collect the matching `Video telemetry` and `Video adaptation` entries from both computers' `%LOCALAPPDATA%\RemoteX\logs\remotex-YYYYMMDD.jsonl` files. Entries include the session ID, UTC time and endpoint role. Record the selected quality and nominated candidate pair. Keep a continuously moving, repeatable workload during each throughput window and collect an idle window separately.

| Run | Required observations | Status |
| --- | --- | --- |
| 720p / 30 FPS | Receiver dimensions within 1280×720, with sustained motion near 30 bitmap submissions per second, no accumulating queue delay, and no visible freeze or corruption. | Pending physical WAN run |
| 1080p / 30 FPS | Repeat against 1920×1080 bounds, with the same workload and measurements. | Pending physical WAN run |
| Constrained WAN | Apply a known limit to the host uplink or viewer downlink. Test both a steady low cap and capacity changes. Verify that requested and configured bitrate decrease, payload follows, picture delivery continues at reduced dimensions/FPS, and quality recovers when capacity returns. | Pending physical WAN run |
| Direct, TURN and LAN | Repeat direct and TURN relay runs and a LAN control run. Check viewer quality changes, host approval, and protected media/input using the existing flows. | Pending physical WAN and full LAN verification |

Identify the first sustained rate drop. Capture below target under motion calls for a capture/backend check. Capture running ahead of encoder output with growing input-queue age points to preprocessing or encoding. Encoder output ahead of RTP submission points to sender queue or send handling. RTP submission ahead of reconstructed access units points to packet delivery or reassembly. Reconstructed access units ahead of decoder output or bitmap submission point to decode or UI work respectively. If all stage rates keep up and interaction is still slow, measure capture-to-display directly and compare on-wire packet timing with the control RTT and local queues.

## Initial local verification before the GPU fix

- All 83 managed unit tests passed, including the 1728×1080-to-1152×720 resolution case, sustained-congestion fallback and recovery, and the missing-feedback case.
- Three focused integration checks passed. They cover Media Foundation encode/decode and resolution change with the available DLL, direct DTLS-SRTP peer negotiation with a valid control RTT on both peers, and malformed SDP rejection.
- Six full-pipeline LAN integration cases failed during authentication before video started. Those runs provide no capture or streaming throughput measurement.
- The first build attempt lacked the Windows SDK headers. The build and copy were subsequently completed with the temporary SDK described above.

## Isolated Windows benchmark, 10 December 2026

Two RemoteX peers used Windows H.264 and encrypted local UDP. The moving desktop fixture supplied the frames and measured decoder output. The constrained direction had a 750 kbps wire budget.

| Balanced starting mode | Median sampled decoder FPS before telemetry changes | Median sampled decoder FPS after telemetry changes |
| --- | ---: | ---: |
| 720p30 | 14.78 (5 samples) | 14.78 (5 samples) |
| 1080p30 | 14.96 (4 samples) | 14.96 (5 samples) |

The table includes periodic viewer samples after reaching the existing 640×360 fallback. This falls below the requested 720p minimum. Across the entire constrained interval, the follow-up runs averaged 14.7 and 14.8 decoded FPS respectively. Both exceeded the 500 ms frame-gap limit. High Quality held 1080p and averaged 4.9 decoded FPS under the same cap.

In the 1080p Balanced trace, the viewer sent its slow-delivery notice at 10:37:08.978 UTC. The host received it 81 ms later, reconfigured the encoder 4 ms after that, and had a 9,599-byte recovery picture ready 10 ms later. The sender finished submitting the picture at 10:37:09.180 and the viewer admitted it at 10:37:09.375. Feedback delivery, sending and receiving the recovery picture accounted for most of that interval.

Video statistics now include SSRC-matched RTCP report jitter on both endpoints and sender RTT when the receiver report references a prior sender report. Both expire after 15 seconds. Throughput uses outgoing video RTP octets and incoming video RTP payload bytes. The DataChannel echo measures control RTT separately. Available outgoing bitrate, receiver jitter-buffer delay and successful retransmissions lack verified measurements. The fixture omits physical display capture and Avalonia presentation. Public TURN allocation, outage recovery and two-hour endurance require separate tests.

A repeat with frame-gap boundaries measured inside each test phase passed all five existing scenarios. Balanced 720p30 and 1080p30 each averaged 30.3 decoded FPS before the cap and 14.9 under it, with a 323 ms longest constrained gap. During the 12 seconds after restoration, they averaged 12.8 and 16.4 FPS respectively. High Quality 1080p30 averaged 4.6 FPS under the cap with an 874 ms gap. The preceding repeat missed the 500 ms Balanced threshold at both starting resolutions, so the single passing repeat does not establish consistent recovery. The release unit suite passed 101 tests.
