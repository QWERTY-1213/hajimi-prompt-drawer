using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PromptDrawer.Models;

namespace PromptDrawer.Services;

public static class SocialExtractor
{
    private static readonly Regex SocialDetectRegex = new(
        @"(bilibili\.com/video/|b23\.tv/|BV1[0-9A-Za-z]{9,}|v\.douyin\.com/|douyin\.com/(video|note)/)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool LooksLikeSocialLink(string text)
        => !string.IsNullOrWhiteSpace(text) && SocialDetectRegex.IsMatch(text);

    public static async Task<SocialExtractResult> ExtractAsync(string rawInput, string nodeExePath, string scriptsDir, CancellationToken ct = default)
    {
        var scriptPath = Path.Combine(scriptsDir, "extract-social.mjs");
        if (!File.Exists(scriptPath))
            return new SocialExtractResult { Ok = false, Error = $"未找到提取脚本：{scriptPath}" };

        var exe = File.Exists(nodeExePath) ? nodeExePath : "node";
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add(scriptPath);

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null)
                return new SocialExtractResult { Ok = false, Error = "无法启动 Node 解析进程。" };

            await proc.StandardInput.WriteAsync(rawInput.AsMemory(), ct);
            proc.StandardInput.Close();

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(18));
            await proc.WaitForExitAsync(timeoutCts.Token);

            var stdout = (await stdoutTask).Trim();
            var stderr = (await stderrTask).Trim();

            if (string.IsNullOrWhiteSpace(stdout))
                return new SocialExtractResult { Ok = false, Error = string.IsNullOrWhiteSpace(stderr) ? "解析脚本未返回内容。" : stderr };

            var res = JsonSerializer.Deserialize<SocialExtractResult>(stdout, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return res ?? new SocialExtractResult { Ok = false, Error = "解析结果格式异常。" };
        }
        catch (OperationCanceledException)
        {
            KillSafe(proc);
            return new SocialExtractResult
            {
                Ok = false,
                Error = ct.IsCancellationRequested ? "已取消提取。" : "解析超时（18秒），已终止子进程，请检查网络或直接粘贴正文。"
            };
        }
        catch (Exception ex)
        {
            KillSafe(proc);
            return new SocialExtractResult { Ok = false, Error = $"调用提取脚本失败：{ex.Message}" };
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static void KillSafe(Process? proc)
    {
        try
        {
            if (proc is not null && !proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch { /* ignore */ }
    }
}
