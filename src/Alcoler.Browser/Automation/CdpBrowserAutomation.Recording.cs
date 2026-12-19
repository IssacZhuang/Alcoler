using System.Diagnostics;
using System.Text.Json;
using Alcoler.Contracts.Browser;

namespace Alcoler.Browser.Automation;

public sealed partial class CdpBrowserAutomation
{
    private CancellationTokenSource? _recordingCancellation;
    private Task? _recordingTask;
    private string _recordingState = "idle";
    private string? _recordingError;
    private byte[]? _recordingMedia;
    private long _recordedMilliseconds;
    private bool _recordingAudioOnly;
    private bool _recordingAudio;
    private string? _recordingAudioWarning;

    private const string StartRecording = """
        function(fps,maxBytes,duration,wantAudio,audioOnly) {
          if(typeof MediaRecorder==='undefined' || (!audioOnly && !HTMLCanvasElement.prototype.captureStream))
            throw Error('WebM recording is not supported by this browser');
          let canvas=null, mixer=null, audioWarning;
          if(!audioOnly){
            canvas=document.createElement('canvas');
            canvas.width=Math.min(innerWidth,1920);canvas.height=Math.min(innerHeight,1080);
          }
          const stream=audioOnly ? new MediaStream() : canvas.captureStream(fps);
          const sources=[];
          function releaseAudio(){
            for(const track of stream.getAudioTracks()){stream.removeTrack(track);track.stop();}
            for(const track of sources)track.stop();
            sources.length=0;
            if(mixer){mixer.close().catch(()=>{});mixer=null;}
          }
          function release(){
            releaseAudio();
            for(const track of stream.getVideoTracks())track.stop();
          }
          function pageAudio(){
            if(!HTMLMediaElement.prototype.captureStream)throw Error('Page media audio capture is not supported by this browser.');
            let skipped=false;
            for(const element of document.querySelectorAll('audio,video')){
              if(element.paused || element.ended)continue;
              // A srcObject can be a live device or display stream owned by the page.
              if(element.srcObject || element.mediaKeys || element.readyState<2){skipped=true;continue;}
              if(sources.length>=8){skipped=true;break;}
              try {
                const capture=element.captureStream();
                for(const track of capture.getTracks()){
                  if(track.kind==='audio' && track.readyState==='live' && track.enabled && !track.muted && sources.length<8)sources.push(track);
                  else track.stop();
                }
              } catch {skipped=true;}
            }
            if(!sources.length)throw Error('No accessible page audio. Start playback on an audio or video element. CORS, protected media and live streams can prevent capture.');
            if(skipped)audioWarning='Some playing media was unavailable or exceeded the eight-source limit.';
            if(sources.length===1)return sources[0];
            // Chromium MediaRecorder uses one audio track. Never reroute the page's playback graph.
            try {
              mixer=new AudioContext();
              if(mixer.state!=='running')throw Error('Audio mixing unavailable');
              const output=mixer.createMediaStreamDestination();
              for(const track of sources)mixer.createMediaStreamSource(new MediaStream([track])).connect(output);
              return output.stream.getAudioTracks()[0];
            } catch {
              const first=sources.shift();
              releaseAudio();
              audioWarning='Audio mixing unavailable; only the first accessible audio track is included.';
              return first;
            }
          }
          function begin(audio){
            const codecs=audioOnly ? ['audio/webm;codecs=opus','audio/webm'] : audio
              ? ['video/webm;codecs=vp9,opus','video/webm;codecs=vp8,opus','video/webm']
              : ['video/webm;codecs=vp9','video/webm;codecs=vp8','video/webm'];
            const mimeType=codecs.find(t=>MediaRecorder.isTypeSupported(t));
            if(!mimeType)throw Error('No WebM MediaRecorder codec is supported for the requested tracks.');
            const recorder=new MediaRecorder(stream,audioOnly ? {mimeType} : {mimeType,videoBitsPerSecond:2000000});
            const state={canvas,recorder,chunks:[],size:0,error:null,done:false};
            state.stop=()=>{clearTimeout(state.timer);if(recorder.state!=='inactive')recorder.stop();};
            state.cancel=()=>{recorder.ondataavailable=null;state.chunks=[];state.stop();release();};
            state.finished=new Promise(resolve=>recorder.onstop=()=>{clearTimeout(state.timer);state.done=true;release();resolve();});
            state.ready=Promise.race([state.finished,new Promise(resolve=>recorder.onstart=()=>resolve())]);
            recorder.onerror=e=>{state.error=e.error?.message || 'MediaRecorder failed';state.stop();};
            recorder.ondataavailable=e=>{
              state.size+=e.data.size;
              if(state.size>maxBytes){state.error='Recording exceeds media size limit';state.chunks=[];state.stop();}
              else if(e.data.size)state.chunks.push(e.data);
            };
            recorder.start(250);
            // The command gate can be busy even while audio keeps arriving in the renderer.
            if(audio)state.timer=setTimeout(()=>{state.expired=true;state.stop();},duration);
            globalThis.__alcolerRecording=state;
            return {mimeType,width:canvas?.width,height:canvas?.height,audio,audioOnly,audioWarning};
          }
          try {
            if(wantAudio){
              try {stream.addTrack(pageAudio());return begin(true);}
              catch(error){
                if(audioOnly)throw error;
                releaseAudio();
                audioWarning='Recording silent video. '+error.message;
              }
            }
            return begin(false);
          } catch(error){release();throw error;}
        }
        """;

    private const string RecordFrame = """
        async function(data){
          const s=globalThis.__alcolerRecording;
          if(!s || s.error)throw Error(s?.error || 'Recording context lost');
          if(s.expired)return false;
          if(!s.canvas)return !s.done;
          if(s.done)throw Error('Recording stopped unexpectedly');
          const image=new Image();image.src='data:image/jpeg;base64,'+data;
          await image.decode();
          s.canvas.getContext('2d').drawImage(image,0,0,s.canvas.width,s.canvas.height);
          await s.ready;
          if(s.error)throw Error(s.error);
          return !s.done;
        }
        """;

    private const string FinishRecording = """
        async function(){
          const s=globalThis.__alcolerRecording;
          if(!s)throw Error('Recording context lost');
          s.stop();await s.finished;
          if(s.error)throw Error(s.error);
          const blob=new Blob(s.chunks,{type:s.recorder.mimeType});s.chunks=[];
          const data=await new Promise((resolve,reject)=>{
            const r=new FileReader();r.onload=()=>resolve(r.result);r.onerror=()=>reject(r.error);r.readAsDataURL(blob);
          });
          delete globalThis.__alcolerRecording;
          return data.slice(data.lastIndexOf(',')+1);
        }
        """;

    private async Task<BrowserActionResult> RecordingAsync(string command, JsonElement input, CancellationToken ct)
    {
        if (command == "record_start")
        {
            if (_recordingTask is { IsCompleted: false }) throw new InvalidOperationException("A recording is already running.");
            var duration = Integer(input, "maxDurationMs", 10000, 100, 90000);
            var fps = Integer(input, "fps", 5, 1, 30);
            var audioOnly = Boolean(input, "audioOnly");
            var audio = Boolean(input, "audio") || audioOnly;
            var context = await ContextAsync(null, ct);
            _recordingError = null;
            _recordingMedia = null;
            _recordedMilliseconds = 0;
            _recordingAudioOnly = audioOnly;
            _recordingAudio = false;
            _recordingAudioWarning = null;
            JsonElement value;
            try
            {
                value = RemoteValue(await CallAsync(context, StartRecording,
                    [D("value", fps), D("value", MaxMedia), D("value", duration), D("value", audio), D("value", audioOnly)], ct, true));
                ct.ThrowIfCancellationRequested();
                _recordingAudio = Boolean(value, "audio");
                _recordingAudioWarning = String(value, "audioWarning");
            }
            catch (Exception ex)
            {
                await DiscardRecordingAsync(context);
                _recordingState = ct.IsCancellationRequested ? "cancelled" : "failed";
                _recordingError = ex.Message;
                throw;
            }
            _recordingCancellation?.Dispose();
            _recordingCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _recordingState = "recording";
            _recordingTask = RecordFramesAsync(context, duration, fps, _recordingCancellation.Token);
            return new(true, Text: "Recording started.", StructuredOutput: value.GetRawText());
        }
        if (command == "record_cancel")
        {
            _recordingCancellation?.Cancel();
            _recordingState = "cancelled";
            _recordingMedia = null;
            return Structured(BrowserJson.Element(D(("state", _recordingState))));
        }
        if (_recordingState == "failed") return new(false, Error: _recordingError ?? "Recording failed.", StructuredOutput: BrowserJson.Serialize(D(("state", _recordingState))));
        var status = D(("state", _recordingState), ("elapsedMs", Interlocked.Read(ref _recordedMilliseconds)),
            ("audio", _recordingAudio), ("audioOnly", _recordingAudioOnly));
        if (_recordingAudioWarning is not null) status["audioWarning"] = _recordingAudioWarning;
        return new(true, StructuredOutput: BrowserJson.Serialize(status), Media: _recordingMedia,
            MediaType: _recordingMedia is null ? null : _recordingAudioOnly ? "audio/webm" : "video/webm",
            MediaFileName: _recordingMedia is null ? null : "recording.webm");
    }

    private Task<bool> DiscardRecordingAsync(FrameContext context) => CleanupAsync("Runtime.evaluate",
        D(("expression", "globalThis.__alcolerRecording?.cancel();delete globalThis.__alcolerRecording;"),
            ("contextId", context.Id), ("returnByValue", true)), context.Session);

    private void RequireRecordingContext(FrameContext context)
    {
        if (!_contexts.TryGetValue(context.FrameId, out var current) || current != context)
            throw new InvalidOperationException("Recording was interrupted by page navigation.");
    }

    private async Task RecordFramesAsync(FrameContext context, int duration, int fps, CancellationToken ct)
    {
        var interval = _recordingAudioOnly ? 250 : 1000 / fps;
        var clock = Stopwatch.StartNew();
        using var frameTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var frameTimer = new Timer(_ => { try { frameTimeout.Cancel(); } catch (ObjectDisposedException) { } });
        try
        {
            while (clock.ElapsedMilliseconds < duration)
            {
                ct.ThrowIfCancellationRequested();
                var frameStart = clock.ElapsedMilliseconds;
                await _gate.WaitAsync(ct);
                try
                {
                    RequireRecordingContext(context);
                    frameTimer.Change(10000, Timeout.Infinite);
                    string? data = null;
                    if (!_recordingAudioOnly)
                    {
                        var frame = await SendAsync("Page.captureScreenshot", D(("format", "jpeg"), ("quality", 65), ("fromSurface", true), ("captureBeyondViewport", false)), frameTimeout.Token);
                        data = RequiredString(frame, "data");
                        if (data.Length > MaxMedia) throw new InvalidOperationException("Recording frame exceeds size limit.");
                    }
                    if (!RemoteValue(await CallAsync(context, RecordFrame, [D("value", data)], frameTimeout.Token, true)).GetBoolean()) break;
                }
                finally { frameTimer.Change(Timeout.Infinite, Timeout.Infinite); _gate.Release(); }
                var elapsed = clock.ElapsedMilliseconds;
                Interlocked.Exchange(ref _recordedMilliseconds, Math.Min(duration, elapsed));
                var delay = Math.Min(duration - elapsed, interval - (elapsed - frameStart));
                if (delay > 0) await Task.Delay((int)delay, ct);
            }
            Interlocked.Exchange(ref _recordedMilliseconds, Math.Min(duration, clock.ElapsedMilliseconds));
            await _gate.WaitAsync(ct);
            try
            {
                RequireRecordingContext(context);
                using var finish = CancellationTokenSource.CreateLinkedTokenSource(ct);
                finish.CancelAfter(10000);
                var result = RemoteValue(await CallAsync(context, FinishRecording, [], finish.Token, true));
                var media = DecodeBounded(result.GetString() ?? "", MaxMedia);
                if (media.Length == 0) throw new InvalidOperationException("Recording did not produce media.");
                _recordingMedia = media;
                _recordingState = "completed";
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { _recordingState = "cancelled"; }
        catch (Exception ex) { _recordingError = ex.Message; _recordingState = "failed"; }
        finally
        {
            if (_recordingState != "completed" && await _gate.WaitAsync(2000))
            {
                try { await DiscardRecordingAsync(context); }
                finally { _gate.Release(); }
            }
        }
    }
}
