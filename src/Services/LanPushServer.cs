using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PromptDrawer.Services;

public sealed record MobilePromptSubmission(string Title, string Content, string Category, string Source, bool CopyToClipboard);
public sealed record MobilePushAck(bool Saved, bool Copied, string Message);

/// <summary>
/// Zero-admin-privilege LAN HTTP/1.1 receiver bound strictly to the user-selected LAN IPv4 address.
/// Hardened against Slowloris (per-request absolute deadline + semaphore concurrency cap),
/// malformed/chunked/truncated bodies, invalid-token brute force, and unawaited save failures.
/// Intended exclusively for trusted personal/home Wi-Fi networks.
/// </summary>
public sealed class LanPushServer : IDisposable
{
    private const int MaxConcurrentClients = 12;
    private const int MaxHeaderBytes = 8 * 1024;
    private const int MaxBodyBytes = 64 * 1024;
    private const int RequestTimeoutMs = 6000;
    private const int MaxAuthFailsPerMinute = 15;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _connSem = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly ConcurrentQueue<DateTime> _recentAuthFails = new();
    private string _token = string.Empty;

    public int Port { get; private set; }
    public string BindIp { get; private set; } = "127.0.0.1";
    public string Token => _token;
    public bool IsRunning => _listener is not null;

    public Func<MobilePromptSubmission, Task<MobilePushAck>>? OnPromptReceivedAsync { get; set; }

    public bool Start(string bindIp, int preferredPort = 18765)
    {
        Stop();
        if (!IPAddress.TryParse(bindIp, out var ipAddr))
            ipAddr = IPAddress.Loopback;

        _token = GenerateToken(8);
        for (int p = preferredPort; p < preferredPort + 15; p++)
        {
            try
            {
                var l = new TcpListener(ipAddr, p);
                l.Start();
                _listener = l;
                BindIp = ipAddr.ToString();
                Port = p;
                _cts = new CancellationTokenSource();
                _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
                return true;
            }
            catch (SocketException) { }
        }
        return false;
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
    }

    public static List<string> GetCandidateLanIps()
    {
        var preferred = new List<string>();
        var others = new List<string>();

        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
            if (desc.Contains("hyper-v") || desc.Contains("wsl") || desc.Contains("docker") ||
                desc.Contains("vmware") || desc.Contains("virtualbox") || desc.Contains("sing-box") ||
                desc.Contains("wintun") || desc.Contains("tun") || desc.Contains("clash") || desc.Contains("v2ray"))
                continue;

            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = ua.Address.ToString();
                if (ip.StartsWith("127.") || ip.StartsWith("169.254.") || ip.StartsWith("198.18.") || ip.StartsWith("198.19."))
                    continue;
                if (ip.StartsWith("192.168.")) preferred.Add(ip);
                else others.Add(ip);
            }
        }

        preferred.AddRange(others);
        if (preferred.Count == 0) preferred.Add("127.0.0.1");
        return preferred.Distinct().ToList();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
                if (!await _connSem.WaitAsync(0, ct))
                {
                    client.Dispose();
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try { await HandleClientAsync(client, ct); }
                    finally { _connSem.Release(); }
                }, CancellationToken.None);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { client?.Dispose(); }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
    {
        using (client)
        using (var reqCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt))
        {
            reqCts.CancelAfter(RequestTimeoutMs);
            var ct = reqCts.Token;
            try
            {
                using var stream = client.GetStream();
                var parsed = await ReadHttpRequestAsync(stream, ct);
                if (parsed.StatusCode != 200)
                {
                    await WriteResponseAsync(stream, parsed.StatusCode, "application/json; charset=utf-8",
                        JsonSerializer.Serialize(new { ok = false, error = parsed.Error }), ct);
                    return;
                }

                var qIdx = parsed.PathAndQuery.IndexOf('?');
                var path = qIdx >= 0 ? parsed.PathAndQuery[..qIdx] : parsed.PathAndQuery;
                Dictionary<string, string> query;
                try
                {
                    query = qIdx >= 0 ? ParseQuery(parsed.PathAndQuery[(qIdx + 1)..]) : new Dictionary<string, string>();
                }
                catch (UriFormatException)
                {
                    await WriteResponseAsync(stream, 400, "text/plain; charset=utf-8", "Bad Request: invalid URL encoding.", ct);
                    return;
                }

                var reqToken = parsed.Headers.TryGetValue("x-token", out var ht) ? ht :
                               query.TryGetValue("t", out var qt) ? qt : string.Empty;

                if (IsRateLimited())
                {
                    await WriteResponseAsync(stream, 429, "text/plain; charset=utf-8", "Too Many Requests", ct);
                    return;
                }

                var expectedBytes = Encoding.UTF8.GetBytes(_token);
                var providedBytes = Encoding.UTF8.GetBytes(reqToken);
                if (providedBytes.Length != expectedBytes.Length || !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
                {
                    RecordAuthFail();
                    await WriteResponseAsync(stream, 403, "text/plain; charset=utf-8", "Forbidden: invalid or missing session token.", ct);
                    return;
                }

                if (parsed.Method == "GET" && (path == "/" || path == "/index.html"))
                {
                    await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", BuildMobileHtml(_token), ct);
                    return;
                }

                if (parsed.Method == "POST" && path == "/api/push")
                {
                    if (OnPromptReceivedAsync is null)
                    {
                        await WriteResponseAsync(stream, 503, "application/json; charset=utf-8",
                            "{\"ok\":false,\"error\":\"桌面端处理器未就绪\"}", ct);
                        return;
                    }

                    MobilePromptSubmission sub;
                    try
                    {
                        using var doc = JsonDocument.Parse(parsed.Body);
                        var root = doc.RootElement;
                        var content = root.TryGetProperty("content", out var cProp) ? (cProp.GetString() ?? "").Trim() : "";
                        var title = root.TryGetProperty("title", out var tProp) ? (tProp.GetString() ?? "").Trim() : "";
                        var copyNow = !root.TryGetProperty("copyNow", out var cpProp) || cpProp.GetBoolean();

                        if (string.IsNullOrWhiteSpace(content))
                        {
                            await WriteResponseAsync(stream, 400, "application/json; charset=utf-8",
                                "{\"ok\":false,\"error\":\"内容不能为空\"}", ct);
                            return;
                        }

                        if (string.IsNullOrWhiteSpace(title))
                        {
                            var firstLine = content.Split('\n')[0].Trim();
                            title = firstLine.Length > 26 ? firstLine[..26] + "…" : firstLine;
                        }

                        var source = "手机快传";
                        if (content.Contains("douyin.com", StringComparison.OrdinalIgnoreCase) || content.Contains("抖音"))
                            source = "抖音手机快传";
                        else if (content.Contains("bilibili.com", StringComparison.OrdinalIgnoreCase) ||
                                 content.Contains("b23.tv", StringComparison.OrdinalIgnoreCase) ||
                                 content.Contains("BV1", StringComparison.OrdinalIgnoreCase))
                            source = "B站手机快传";

                        sub = new MobilePromptSubmission(title, content, "📥 抖音/B站与自建", source, copyNow);
                    }
                    catch
                    {
                        await WriteResponseAsync(stream, 400, "application/json; charset=utf-8",
                            "{\"ok\":false,\"error\":\"JSON 格式无效\"}", ct);
                        return;
                    }

                    var ack = await OnPromptReceivedAsync(sub).WaitAsync(ct);
                    var respJson = JsonSerializer.Serialize(new
                    {
                        ok = ack.Saved,
                        saved = ack.Saved,
                        copied = ack.Copied,
                        message = ack.Message
                    });
                    await WriteResponseAsync(stream, ack.Saved ? 200 : 500, "application/json; charset=utf-8", respJson, ct);
                    return;
                }

                await WriteResponseAsync(stream, 404, "text/plain; charset=utf-8", "Not Found", ct);
            }
            catch { /* timeout or client disconnect */ }
        }
    }

    private bool IsRateLimited()
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-1);
        while (_recentAuthFails.TryPeek(out var ts) && ts < cutoff) _recentAuthFails.TryDequeue(out _);
        return _recentAuthFails.Count >= MaxAuthFailsPerMinute;
    }

    private void RecordAuthFail() => _recentAuthFails.Enqueue(DateTime.UtcNow);

    private readonly record struct ParsedHttp(int StatusCode, string Error, string Method, string PathAndQuery, Dictionary<string, string> Headers, string Body);

    private static async Task<ParsedHttp> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        int headerEnd = -1;
        int contentLength = 0;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string method = "", pathAndQuery = "";

        while (true)
        {
            int n = await stream.ReadAsync(buffer, ct);
            if (n <= 0) break;
            ms.Write(buffer, 0, n);

            if (headerEnd < 0)
            {
                headerEnd = FindHeaderEnd(ms.GetBuffer(), (int)ms.Length);
                if (headerEnd > MaxHeaderBytes || (headerEnd < 0 && ms.Length > MaxHeaderBytes + 4))
                    return new ParsedHttp(431, "请求头过大", "", "", headers, "");

                if (headerEnd >= 0)
                {
                    var headStr = Encoding.ASCII.GetString(ms.GetBuffer(), 0, headerEnd);
                    var lines = headStr.Split("\r\n");
                    if (lines.Length == 0)
                        return new ParsedHttp(400, "空请求行", "", "", headers, "");
                    var parts = lines[0].Split(' ');
                    if (parts.Length != 3 || (parts[2] != "HTTP/1.1" && parts[2] != "HTTP/1.0"))
                        return new ParsedHttp(400, "无效 HTTP 请求行", "", "", headers, "");
                    method = parts[0].ToUpperInvariant();
                    pathAndQuery = parts[1];

                    bool seenContentLength = false;
                    foreach (var line in lines.Skip(1))
                    {
                        var idx = line.IndexOf(':');
                        if (idx <= 0) return new ParsedHttp(400, "非法请求头格式", "", "", headers, "");
                        var k = line[..idx].Trim();
                        var v = line[(idx + 1)..].Trim();

                        if (k.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                            return new ParsedHttp(501, "不支持 Transfer-Encoding 分块传输", "", "", headers, "");

                        if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        {
                            if (seenContentLength)
                                return new ParsedHttp(400, "重复的 Content-Length", "", "", headers, "");
                            seenContentLength = true;
                            if (v.Length == 0 || !v.All(char.IsAsciiDigit) || !int.TryParse(v, out contentLength))
                                return new ParsedHttp(400, "非法的 Content-Length", "", "", headers, "");
                            if (contentLength > MaxBodyBytes)
                                return new ParsedHttp(413, "请求体超过 64KB 限制", "", "", headers, "");
                        }
                        headers[k] = v;
                    }
                }
            }

            if (headerEnd >= 0)
            {
                long bodyHave = ms.Length - (headerEnd + 4);
                if (bodyHave >= contentLength) break;
                if (ms.Length > MaxHeaderBytes + MaxBodyBytes + 64)
                    return new ParsedHttp(413, "请求体超限", "", "", headers, "");
            }
        }

        if (headerEnd < 0) return new ParsedHttp(400, "请求头不完整", "", "", headers, "");
        int bodyStart = headerEnd + 4;
        long receivedBodyLen = ms.Length - bodyStart;
        if (receivedBodyLen < contentLength)
            return new ParsedHttp(400, "请求正文被提前截断", "", "", headers, "");

        var raw = ms.ToArray();
        var body = contentLength > 0 ? Encoding.UTF8.GetString(raw, bodyStart, contentLength) : string.Empty;
        return new ParsedHttp(200, "", method, pathAndQuery, headers, body);
    }

    private static int FindHeaderEnd(byte[] buf, int len)
    {
        for (int i = 0; i <= len - 4; i++)
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        return -1;
    }

    private static Dictionary<string, string> ParseQuery(string q)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0)
                map[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return map;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int code, string contentType, string body, CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var status = code switch
        {
            200 => "OK", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found",
            413 => "Payload Too Large", 429 => "Too Many Requests", 431 => "Request Header Fields Too Large",
            500 => "Internal Server Error", 501 => "Not Implemented", 503 => "Service Unavailable", _ => "Error"
        };
        var head = $"HTTP/1.1 {code} {status}\r\n" +
                   $"Content-Type: {contentType}\r\n" +
                   $"Content-Length: {bodyBytes.Length}\r\n" +
                   "X-Content-Type-Options: nosniff\r\n" +
                   "Referrer-Policy: no-referrer\r\n" +
                   "Cache-Control: no-store\r\n" +
                   "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(bodyBytes, ct);
        await stream.FlushAsync(ct);
    }

    private static string GenerateToken(int len)
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var bytes = RandomNumberGenerator.GetBytes(len);
        var sb = new StringBuilder(len);
        foreach (var b in bytes) sb.Append(chars[b % chars.Length]);
        return sb.ToString();
    }

    private static string BuildMobileHtml(string token) => $$"""
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1">
<title>手机快传 → 电脑提示词抽屉</title>
<style>
  * { box-sizing: border-box; }
  body { margin: 0; font-family: -apple-system, BlinkMacSystemFont, "PingFang SC", "Microsoft YaHei", sans-serif;
         background: #131314; color: #E3E3E3; padding: 18px; }
  .card { max-width: 560px; margin: 0 auto; background: #1E1F20; border: 1px solid #2D2F33;
          border-radius: 14px; padding: 18px; box-shadow: 0 12px 32px rgba(0,0,0,.45); }
  h1 { margin: 0 0 6px; font-size: 19px; }
  .sub { color: #9AA0A6; font-size: 13px; margin: 0 0 12px; line-height: 1.5; }
  .warn { background: #17202D; border: 1px solid #2E4B73; color: #A8C7FA; font-size: 12px;
          border-radius: 8px; padding: 8px 10px; margin-bottom: 12px; line-height: 1.45; }
  label { display: block; font-size: 13px; color: #C4C7C5; margin: 10px 0 6px; }
  input, textarea { width: 100%; border-radius: 9px; border: 1px solid #30343A; background: #0E0F11;
                    color: #E3E3E3; padding: 11px 12px; font-size: 15px; outline: none; }
  textarea { min-height: 180px; resize: vertical; line-height: 1.5; }
  input:focus, textarea:focus { border-color: #8AB4F8; }
  .row { display: flex; align-items: center; gap: 8px; margin: 12px 0; font-size: 14px; color: #D2D5DA; }
  .row input { width: 18px; height: 18px; margin: 0; accent-color: #8AB4F8; }
  .btns { display: flex; gap: 10px; margin-top: 14px; }
  button { flex: 1; border: none; border-radius: 10px; padding: 13px; font-size: 15px; font-weight: 600; cursor: pointer; }
  .primary { background: #8AB4F8; color: #062E6F; }
  .ghost { background: #232528; color: #E3E3E3; border: 1px solid #3C4043; flex: 0.45; }
  #msg { margin-top: 12px; font-size: 14px; min-height: 20px; line-height: 1.5; }
  .ok { color: #81C995; } .err { color: #F28B82; }
</style>
</head>
<body>
<div class="card">
  <h1>📋 手机快传到电脑剪贴板</h1>
  <p class="sub">把抖音 / B站看到的提示词原文或分享口令粘进来，一键存入电脑抽屉并写入剪贴板。</p>
  <div class="warn">仅限自家/可信 Wi-Fi 使用（局域网明文通道，勿传账号密码）。如发的是视频链接，电脑端可再点「🎬 提取链接」拉取简介/热评。</div>
  <label>标题（可留空，自动截取首行）</label>
  <input id="title" placeholder="例如：抖音看到的去AI味提示词">
  <label>提示词正文或抖音/B站分享口令 *</label>
  <textarea id="content" placeholder="长按粘贴提示词正文、抖音口令或 B站链接..."></textarea>
  <label class="row"><input id="copyNow" type="checkbox" checked> 发送后同时写入电脑剪贴板（电脑直接 Ctrl+V）</label>
  <div class="btns">
    <button class="ghost" onclick="pasteClip()">粘剪贴板</button>
    <button class="primary" onclick="send()">发送到电脑</button>
  </div>
  <div id="msg"></div>
</div>
<script>
const TOKEN = "{{token}}";
// Strip token from browser address bar immediately after load
try { history.replaceState(null, "", "/"); } catch {}
async function pasteClip() {
  try {
    const t = await navigator.clipboard.readText();
    if (t) document.getElementById('content').value = t;
  } catch { show('浏览器未授予读剪贴板权限，请直接在文本框长按粘贴', true); }
}
async function send() {
  const content = document.getElementById('content').value.trim();
  const title = document.getElementById('title').value.trim();
  const copyNow = document.getElementById('copyNow').checked;
  if (!content) { show('请先粘贴提示词内容', true); return; }
  try {
    const r = await fetch('/api/push', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Token': TOKEN },
      body: JSON.stringify({ title, content, copyNow })
    });
    const d = await r.json();
    if (d.ok) {
      show('✓ ' + (d.message || '已保存到电脑'), false);
      document.getElementById('title').value = '';
      document.getElementById('content').value = '';
    } else {
      show(d.error || d.message || '发送失败', true);
    }
  } catch (e) { show('连不上电脑，请确认手机和电脑在同一可信 Wi-Fi，且电脑端服务未停止', true); }
}
function show(text, isErr) {
  const el = document.getElementById('msg');
  el.textContent = text;
  el.className = isErr ? 'err' : 'ok';
}
</script>
</body>
</html>
""";

    public void Dispose()
    {
        Stop();
        _connSem.Dispose();
    }
}
