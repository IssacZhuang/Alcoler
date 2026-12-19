using System.Buffers;
using System.Text;
using System.Text.Json;
using Alcoler.Contracts.Browser;
using Alcoler.Contracts.Models;

namespace Alcoler.Browser.Automation;

public sealed partial class CdpBrowserAutomation
{
    private async Task<BrowserActionResult> SnapshotAsync(JsonElement input, bool dom, CancellationToken ct)
    {
        var context = await ContextForInputAsync(input, ct);
        var generation = _generation;
        var sequence = Interlocked.Increment(ref _snapshotSequence);
        var maxChars = Integer(input, "maxChars", MaxText, 1, MaxText);
        var maxDepth = Integer(input, "maxDepth", 30, 0, 100);
        if (dom)
        {
            string? scope = null;
            JsonElement value;
            try
            {
                if (Locator(input, false) is not null) scope = await ResolveObjectAsync(input, context, ct);
                await RetireReferencesAsync(generation * 100000L + sequence);
                _referenceContexts[context] = 0;
                value = scope is null
                    ? await EvaluateValueAsync(context, $"__alcolerAutomation.snapshot({_referenceEpoch},1000,document,{(Boolean(input, "includeHidden") ? "true" : "false")})", ct)
                    : RemoteValue(await CallObjectAsync(context, scope, "function(epoch,hidden){return __alcolerAutomation.snapshot(epoch,1000,this,hidden);}", [D("value", _referenceEpoch), D("value", Boolean(input, "includeHidden"))], ct, true));
            }
            finally { if (scope is not null) await ReleaseAsync(scope, context.Session); }
            foreach (var item in value.EnumerateArray())
                if (String(item, "ref") is { } reference) _references[reference] = new(generation, context.FrameId, null);
            // The budget counts source raw lengths; the array text must be writer-normalized, not raw-concatenated.
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartArray();
                var used = 2;
                foreach (var item in value.EnumerateArray())
                {
                    var rawLength = item.GetRawText().Length;
                    if (used + rawLength + 1 > maxChars) break;
                    item.WriteTo(writer);
                    used += rawLength + 1;
                }
                writer.WriteEndArray();
                writer.Flush();
            }
            return Structured(Encoding.UTF8.GetString(buffer.WrittenSpan));
        }
        var frames = new List<string> { context.FrameId };
        var scoped = Locator(input, false) is not null;
        if (!scoped)
        {
            var frameTree = await SendAsync("Page.getFrameTree", null, ct);
            void Collect(JsonElement branch)
            {
                var frame = branch.GetProperty("frame");
                if (String(frame, "id") is { } id && !frames.Contains(id)) frames.Add(id);
                if (branch.TryGetProperty("childFrames", out var children)) foreach (var child in children.EnumerateArray()) Collect(child);
            }
            Collect(frameTree.GetProperty("frameTree"));
        }
        var nodesById = new Dictionary<(string Frame, string NodeId), JsonElement>();
        var childIds = new HashSet<(string Frame, string NodeId)>();
        foreach (var frame in frames.Take(64))
        {
            var frameContext = frame == context.FrameId ? context : await ContextAsync(frame, ct);
            // SendAsync results are standalone clones, so scoped nodes can be iterated without re-wrapping through a new document.
            IEnumerable<JsonElement> nodes;
            if (scoped)
            {
                var id = await ResolveObjectAsync(input, frameContext, ct);
                try
                {
                    var description = await SendAsync("DOM.describeNode", D("objectId", id), ct, frameContext.Session);
                    var tree = await SendAsync("Accessibility.getFullAXTree", D("depth", maxDepth, "frameId", frame), ct, frameContext.Session);
                    var backend = description.GetProperty("node").GetProperty("backendNodeId").GetInt32();
                    var selected = default(JsonElement);
                    foreach (var candidate in tree.GetProperty("nodes").EnumerateArray())
                        if (candidate.TryGetProperty("backendDOMNodeId", out var candidateBackend) && candidateBackend.GetInt32() == backend)
                        {
                            selected = candidate;
                            break;
                        }
                    if (selected.ValueKind == JsonValueKind.Undefined) throw new InvalidOperationException("Element is not present in the accessibility tree; use dom_snapshot.");
                    var reachable = new HashSet<string>();
                    var all = tree.GetProperty("nodes").EnumerateArray().ToDictionary(n => RequiredString(n, "nodeId"));
                    void Visit(JsonElement n)
                    {
                        if (!reachable.Add(RequiredString(n, "nodeId"))) return;
                        if (n.TryGetProperty("childIds", out var cs)) foreach (var c in cs.EnumerateArray()) if (all.TryGetValue(c.GetString()!, out var child)) Visit(child);
                    }
                    Visit(selected);
                    var selectedNodes = new List<JsonElement>(reachable.Count);
                    foreach (var pair in all) if (reachable.Contains(pair.Key)) selectedNodes.Add(pair.Value);
                    nodes = selectedNodes;
                }
                finally { await ReleaseAsync(id, frameContext.Session); }
            }
            else nodes = (await SendAsync("Accessibility.getFullAXTree", D("depth", maxDepth, "frameId", frame), ct, frameContext.Session)).GetProperty("nodes").EnumerateArray();
            foreach (var node in nodes)
            {
                var key = (frame, RequiredString(node, "nodeId"));
                nodesById[key] = node;
                if (node.TryGetProperty("childIds", out var children))
                    foreach (var child in children.EnumerateArray()) childIds.Add((frame, child.GetString() ?? ""));
            }
        }
        await RetireReferencesAsync(generation * 100000L + sequence);
        var text = new StringBuilder();
        var structured = new StringBuilder();
        structured.Append("{\"generation\":").Append(generation).Append(",\"nodes\":[");
        var visited = new HashSet<(string Frame, string NodeId)>();
        var structuredLength = 100;
        var truncated = false;
        var index = 0;
        var entryBuffer = new ArrayBufferWriter<byte>();
        void Append((string Frame, string NodeId) key, JsonElement node, int depth)
        {
            var nodeFrame = key.Frame;
            if (depth > maxDepth || text.Length >= maxChars || !visited.Add(key)) return;
            var ignored = Boolean(node, "ignored");
            var role = AxValue(node, "role");
            var name = AxValue(node, "name");
            var meaningful = !ignored && role is not ("none" or "generic" or "InlineTextBox");
            if (Boolean(input, "includeHidden") || meaningful)
            {
                var reference = node.TryGetProperty("backendDOMNodeId", out var backend) ? $"a{generation}_{sequence}_{++index}" : null;
                if (reference is not null) _references[reference] = new(generation, String(node, "frameId") ?? nodeFrame, backend.GetInt32());
                Dictionary<string, object?>? states = null;
                if (node.TryGetProperty("properties", out var properties)) foreach (var p in properties.EnumerateArray())
                {
                    var stateName = String(p, "name");
                    if (stateName is not null && p.TryGetProperty("value", out var state) && state.TryGetProperty("value", out var stateValue))
                        (states ??= new Dictionary<string, object?>())[stateName] = stateValue;
                }
                var value = AxValue(node, "value");
                var shortName = Truncate(name, 1000);
                var shortValue = Truncate(value, 1000);
                // Key order and escaping must match BrowserJson's writer defaults; entryJson feeds both budgets and the structured text.
                entryBuffer.Clear();
                using (var entryWriter = new Utf8JsonWriter(entryBuffer))
                {
                    entryWriter.WriteStartObject();
                    if (reference is null) entryWriter.WriteNull("ref");
                    else entryWriter.WriteString("ref", reference);
                    entryWriter.WriteString("role", role);
                    entryWriter.WriteString("name", shortName);
                    entryWriter.WriteString("value", shortValue);
                    entryWriter.WriteNumber("depth", depth);
                    entryWriter.WritePropertyName("states");
                    entryWriter.WriteStartObject();
                    if (states is not null)
                        foreach (var state in states)
                        {
                            entryWriter.WritePropertyName(state.Key);
                            if (state.Value is JsonElement element) element.WriteTo(entryWriter);
                            else entryWriter.WriteNullValue();
                        }
                    entryWriter.WriteEndObject();
                    entryWriter.WriteEndObject();
                    entryWriter.Flush();
                }
                var entryJson = Encoding.UTF8.GetString(entryBuffer.WrittenSpan);
                var entryLength = entryJson.Length + 1;
                var checkpoint = text.Length;
                text.Append(' ', Math.Min(depth, 100) * 2).Append(role);
                if (name.Length > 0) text.Append(' ').Append(BrowserJson.Serialize(shortName));
                if (reference is not null) text.Append(" [ref=").Append(reference).Append(']');
                if (states is not null)
                    foreach (var state in states)
                        if (state.Key is "checked" or "disabled" or "expanded" or "selected" or "focused" or "required" or "level" or "readonly" or "pressed")
                            text.Append(' ').Append(state.Key).Append('=').Append(state.Value);
                if (value.Length > 0) text.Append(" value=").Append(BrowserJson.Serialize(shortValue));
                if (text.Length + 1 > maxChars || structuredLength + entryLength > MaxText)
                {
                    truncated = true;
                    text.Length = checkpoint;
                    if (reference is not null) _references.TryRemove(reference, out _);
                    return;
                }
                text.AppendLine();
                if (structuredLength > 100) structured.Append(',');
                structured.Append(entryJson);
                structuredLength += entryLength;
            }
            if (node.TryGetProperty("childIds", out var children)) foreach (var child in children.EnumerateArray())
            {
                var childKey = (nodeFrame, child.GetString() ?? "");
                if (nodesById.TryGetValue(childKey, out var next)) Append(childKey, next, depth + (meaningful ? 1 : 0));
            }
        }
        foreach (var root in nodesById) if (!childIds.Contains(root.Key)) Append(root.Key, root.Value, 0);
        structured.Append("],\"truncated\":").Append(truncated ? "true" : "false").Append('}');
        return new(true, Text: Truncate(text.ToString(), maxChars), StructuredOutput: structured.ToString());
    }

    private static string AxValue(JsonElement node, string property)
    {
        if (!node.TryGetProperty(property, out var p) || !p.TryGetProperty("value", out var value)) return "";
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString();
    }

    private async Task<BrowserActionResult> ScreenshotAsync(JsonElement input, CancellationToken ct)
    {
        Dictionary<string, object?>? clip = null;
        var fullPage = Boolean(input, "fullPage");
        if (Locator(input, false) is not null)
        {
            if (fullPage || input.TryGetProperty("clip", out _)) throw new ArgumentException("Element screenshots cannot also specify fullPage or clip.");
            await ActionableAsync(input, true, ct, false);
            var box = RemoteValue(await WithElementAsync(input, "function(){const r=this.getBoundingClientRect();return {x:r.x+scrollX,y:r.y+scrollY,width:r.width,height:r.height};}", [], ct, true));
            var context = await ContextForInputAsync(input, ct);
            var offset = await FrameOffsetAsync(context.FrameId, ct);
            clip = ScreenshotClip(Number(box, "x") + offset.X, Number(box, "y") + offset.Y, Number(box, "width"), Number(box, "height"));
        }
        else if (input.TryGetProperty("clip", out var explicitClip))
        {
            if (fullPage) throw new ArgumentException("fullPage and clip are mutually exclusive.");
            clip = ScreenshotClip(Number(explicitClip, "x"), Number(explicitClip, "y"), Number(explicitClip, "width"), Number(explicitClip, "height"));
        }
        else if (fullPage)
        {
            var metrics = await SendAsync("Page.getLayoutMetrics", null, ct);
            var size = metrics.TryGetProperty("cssContentSize", out var css) ? css : metrics.GetProperty("contentSize");
            clip = ScreenshotClip(0, 0, Number(size, "width"), Number(size, "height"));
        }
        else if ((long)_viewportWidth * _viewportHeight > 16000000) throw new InvalidOperationException("Screenshot exceeds 16 million pixels.");
        var parameters = D(("format", "png"), ("fromSurface", true), ("captureBeyondViewport", clip is not null));
        if (clip is not null) parameters["clip"] = clip;
        var result = await SendAsync("Page.captureScreenshot", parameters, ct);
        var png = DecodeBounded(RequiredString(result, "data"), MaxMedia);
        return new(true, ScreenshotPng: png);
    }

    private static Dictionary<string, object?> ScreenshotClip(double x, double y, double width, double height)
    {
        if (x < 0 || y < 0 || width <= 0 || height <= 0 || width > 32767 || height > 32767 || width * height > 16000000)
            throw new ArgumentException("Screenshot clip must be positive and at most 16 million CSS pixels.");
        return D(("x", x), ("y", y), ("width", width), ("height", height), ("scale", 1));
    }

    private async Task<BrowserActionResult> DialogAsync(JsonElement input, CancellationToken ct)
    {
        var operation = String(input, "operation") ?? "status";
        if (operation == "status") return Structured(BrowserJson.Element(D(("open", _dialog is not null), ("dialog", _dialog))));
        if (operation is not ("accept" or "dismiss")) throw new ArgumentException("Dialog operation must be status, accept, or dismiss.");
        if (_dialog is null) throw new InvalidOperationException("No JavaScript dialog is open.");
        _sideEffect = true;
        await SendAsync("Page.handleJavaScriptDialog", D(("accept", operation == "accept"), ("promptText", String(input, "text") ?? "")), ct);
        _dialog = null;
        return new(true);
    }

    private async Task<BrowserActionResult> DownloadMediaAsync(JsonElement input, CancellationToken ct)
    {
        var context = await ContextAsync(null, ct);
        var url = RequiredString(input, "url");
        var result = await CallAsync(context, """
            async function(url,maxBytes) {
              const u=new URL(url,location.href);
              if(!['http:','https:','blob:','data:'].includes(u.protocol))throw Error('Media URL protocol is not supported');
              const response=await fetch(u.href,{credentials:'include'});
              if(!response.ok)throw Error('Media fetch failed: '+response.status);
              if(Number(response.headers.get('content-length'))>maxBytes)throw Error('Media exceeds size limit');
              const reader=response.body?.getReader();
              let blob;
              if(reader){const chunks=[];let size=0;try{while(true){const {done,value}=await reader.read();if(done)break;size+=value.byteLength;if(size>maxBytes)throw Error('Media exceeds size limit');chunks.push(value);}}finally{await reader.cancel();}blob=new Blob(chunks,{type:response.headers.get('content-type')||'application/octet-stream'});}
              else {blob=await response.blob();if(blob.size>maxBytes)throw Error('Media exceeds size limit');}
              const mime=blob.type.split(';',1)[0].trim();
              let converted=false,warning=null;
              if(mime.startsWith('image/')&&!['image/png','image/jpeg','image/gif','image/webp'].includes(mime)){
                let image;
                try{
                  image=await createImageBitmap(blob);
                  if(!image.width||!image.height||image.width>32767||image.height>32767||image.width*image.height>16000000)throw Error('Image exceeds pixel limit');
                  const canvas=new OffscreenCanvas(image.width,image.height);
                  const context=canvas.getContext('2d');
                  if(!context)throw Error('Image conversion is unavailable');
                  context.drawImage(image,0,0);
                  const png=await canvas.convertToBlob({type:'image/png'});
                  if(!png.size||png.size>maxBytes)throw Error('Converted image exceeds size limit');
                  blob=png;converted=true;
                }catch(error){warning='Image preview unavailable; original file retained: '+String(error?.message||error);}
                finally{image?.close();}
              }
              const data=await new Promise((resolve,reject)=>{const r=new FileReader();r.onload=()=>resolve(r.result);r.onerror=()=>reject(r.error);r.readAsDataURL(blob);});
              return {type:blob.type,data:data.slice(data.lastIndexOf(',')+1),converted,warning};
            }
            """, [D(("value", url)), D(("value", MaxMedia))], ct, true);
        var value = RemoteValue(result);
        var data = DecodeBounded(RequiredString(value, "data"), MaxMedia);
        var type = String(value, "type") ?? "application/octet-stream";
        type = MediaFormats.CanonicalMimeType(type) ?? type;
        var fileName = SafeFileName(String(input, "fileName") ?? $"media.{MediaFormats.Extension(type) ?? "bin"}");
        var converted = Boolean(value, "converted");
        if (converted)
        {
            var stem = Path.GetFileNameWithoutExtension(fileName);
            fileName = stem[..Math.Min(stem.Length, 124)] + ".png";
        }
        return new(true, Text: converted ? "Downloaded image converted to PNG for model compatibility." : String(value, "warning"),
            Media: data, MediaType: type, MediaFileName: fileName);
    }

    private static byte[] DecodeBounded(string base64, int maxBytes)
    {
        if (base64.Length > (maxBytes + 2L) / 3 * 4) throw new InvalidOperationException("Media exceeds the byte limit.");
        var bytes = Convert.FromBase64String(base64);
        if (bytes.Length > maxBytes) throw new InvalidOperationException("Media exceeds the byte limit.");
        return bytes;
    }
    private static string SafeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        if (name.Length == 0 || name.Length > 128 || name.Any(c => c < 32 || "<>:\"|?*".Contains(c))) throw new ArgumentException("Invalid media file name.");
        return name;
    }
}
