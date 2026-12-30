using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ClashNetSwitcher.Models;

namespace ClashNetSwitcher.Services
{
    public sealed class ReleaseInfo
    {
        public string Version { get; set; } = "";
        public string TagName { get; set; } = "";
        public string Name { get; set; } = "";
        public string Notes { get; set; } = "";
        public string HtmlUrl { get; set; } = "";
        public string AssetName { get; set; } = "";
        public string AssetUrl { get; set; } = "";
        public long AssetSize { get; set; }
        public string? ChecksumsUrl { get; set; }
    }

    public sealed class UpdateCheckResult
    {
        public bool IsAvailable { get; set; }
        public ReleaseInfo? Release { get; set; }
        public string CurrentVersion { get; set; } = "";
        public string? ErrorMessage { get; set; }
    }

    public sealed class UpdateChecker
    {
        public static readonly UpdateChecker Shared = new UpdateChecker();
        public const string Repo = "DylanSu0102/ClashDualNet";

        public string CurrentVersion
        {
            get
            {
                var v = Assembly.GetExecutingAssembly().GetName().Version;
                if (v != null)
                {
                    return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
                }
                return "3.1.1";
            }
        }

        public static string NormalizeVersion(string raw)
        {
            var v = (raw ?? "").Trim();
            if (v.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                v = v.Substring(1);
            }
            var dash = v.IndexOf('-');
            if (dash >= 0)
            {
                v = v.Substring(0, dash);
            }
            return v;
        }

        public static int CompareSemVer(string a, string b)
        {
            int[] Parse(string s)
            {
                var parts = NormalizeVersion(s).Split('.');
                var result = new int[3];
                for (int i = 0; i < 3; i++)
                {
                    if (i < parts.Length && int.TryParse(parts[i], out var n))
                        result[i] = n;
                }
                return result;
            }

            var pa = Parse(a);
            var pb = Parse(b);
            for (int i = 0; i < 3; i++)
            {
                if (pa[i] < pb[i]) return -1;
                if (pa[i] > pb[i]) return 1;
            }
            return 0;
        }

        private static bool IsLocalPortOpen(int port)
        {
            try
            {
                using var client = new TcpClient();
                var ar = client.BeginConnect("127.0.0.1", port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(150)) return false;
                client.EndConnect(ar);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static int? DetectLocalProxyPort()
        {
            foreach (var port in new[] { 7897, 7890 })
            {
                if (IsLocalPortOpen(port)) return port;
            }
            return null;
        }

        private HttpClient CreateClient(int? proxyPort, TimeSpan timeout)
        {
            var handler = new HttpClientHandler();
            if (proxyPort.HasValue)
            {
                handler.UseProxy = true;
                handler.Proxy = new WebProxy($"http://127.0.0.1:{proxyPort.Value}");
            }
            else
            {
                handler.UseProxy = false;
            }

            var client = new HttpClient(handler) { Timeout = timeout };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"ClashDualNet/{CurrentVersion}");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            return client;
        }

        private async Task<(string? Body, string? Error)> FetchStringWithFallbackAsync(string url, TimeSpan timeout)
        {
            var proxyPort = DetectLocalProxyPort();
            var attempts = proxyPort.HasValue ? new int?[] { null, proxyPort } : new int?[] { null };
            string? lastError = null;

            foreach (var port in attempts)
            {
                try
                {
                    using var client = CreateClient(port, timeout);
                    using var resp = await client.GetAsync(url).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        lastError = $"HTTP {(int)resp.StatusCode}";
                        continue;
                    }
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return (body, null);
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                }
            }
            return (null, lastError ?? "网络请求失败");
        }

        public async Task<UpdateCheckResult> CheckForUpdatesAsync()
        {
            var curVer = CurrentVersion;
            var apiUrl = $"https://api.github.com/repos/{Repo}/releases/latest";
            var (body, err) = await FetchStringWithFallbackAsync(apiUrl, TimeSpan.FromSeconds(12)).ConfigureAwait(false);
            if (body == null)
            {
                return new UpdateCheckResult
                {
                    IsAvailable = false,
                    CurrentVersion = curVer,
                    ErrorMessage = $"检查更新失败：{err}"
                };
            }

            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(tagName))
                {
                    return new UpdateCheckResult { IsAvailable = false, CurrentVersion = curVer, ErrorMessage = "Release 信息缺少 tag_name。" };
                }

                var latestVer = NormalizeVersion(tagName);
                if (CompareSemVer(latestVer, curVer) <= 0)
                {
                    return new UpdateCheckResult { IsAvailable = false, CurrentVersion = curVer };
                }

                var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? tagName : tagName;
                var notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
                var htmlUrl = root.TryGetProperty("html_url", out var htmlEl)
                    ? htmlEl.GetString() ?? $"https://github.com/{Repo}/releases/latest"
                    : $"https://github.com/{Repo}/releases/latest";

                string? assetName = null;
                string? assetUrl = null;
                long assetSize = 0;
                string? checksumsUrl = null;

                if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assetsEl.EnumerateArray())
                    {
                        var aName = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        var aUrl = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() ?? "" : "";
                        var aSize = asset.TryGetProperty("size", out var sEl) ? sEl.GetInt64() : 0L;
                        if (string.IsNullOrEmpty(aName) || string.IsNullOrEmpty(aUrl)) continue;

                        if (string.Equals(aName, "checksums.txt", StringComparison.OrdinalIgnoreCase))
                        {
                            checksumsUrl = aUrl;
                        }
                        else if (aName.EndsWith("-Windows-x64.zip", StringComparison.OrdinalIgnoreCase) ||
                                 (aName.IndexOf("Windows", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                  aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                        {
                            assetName = aName;
                            assetUrl = aUrl;
                            assetSize = aSize;
                        }
                    }
                }

                if (string.IsNullOrEmpty(assetName) || string.IsNullOrEmpty(assetUrl))
                {
                    return new UpdateCheckResult
                    {
                        IsAvailable = false,
                        CurrentVersion = curVer,
                        ErrorMessage = $"发现新版本 {tagName}，但未找到 Windows x64 安装包。"
                    };
                }

                return new UpdateCheckResult
                {
                    IsAvailable = true,
                    CurrentVersion = curVer,
                    Release = new ReleaseInfo
                    {
                        Version = latestVer,
                        TagName = tagName,
                        Name = name,
                        Notes = notes,
                        HtmlUrl = htmlUrl,
                        AssetName = assetName,
                        AssetUrl = assetUrl,
                        AssetSize = assetSize,
                        ChecksumsUrl = checksumsUrl
                    }
                };
            }
            catch (Exception ex)
            {
                AppLogger.Error("CheckForUpdatesAsync parse failed", ex);
                return new UpdateCheckResult
                {
                    IsAvailable = false,
                    CurrentVersion = curVer,
                    ErrorMessage = $"解析更新信息失败：{ex.Message}"
                };
            }
        }

        private async Task<string?> DownloadFileWithFallbackAsync(
            string url,
            string destPath,
            string assetName,
            Action<double, string> onProgress)
        {
            var proxyPort = DetectLocalProxyPort();
            var attempts = proxyPort.HasValue ? new int?[] { null, proxyPort } : new int?[] { null };
            string? lastError = null;

            foreach (var port in attempts)
            {
                try
                {
                    using var client = CreateClient(port, TimeSpan.FromMinutes(5));
                    using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        lastError = $"HTTP {(int)resp.StatusCode}";
                        continue;
                    }

                    var total = resp.Content.Headers.ContentLength ?? -1L;
                    using var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    using (var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        var buffer = new byte[81920];
                        long downloaded = 0;
                        int read;
                        int lastPct = -1;
                        while ((read = await src.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                        {
                            await dst.WriteAsync(buffer, 0, read).ConfigureAwait(false);
                            downloaded += read;
                            if (total > 0)
                            {
                                var frac = Math.Clamp((double)downloaded / total, 0.0, 1.0);
                                var pct = (int)Math.Round(frac * 100);
                                if (pct != lastPct)
                                {
                                    lastPct = pct;
                                    onProgress(frac, $"正在下载 {assetName}… {pct}%");
                                }
                            }
                        }
                    }
                    return null;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                }
            }
            return lastError ?? "下载失败";
        }

        private static string ComputeSha256(string filePath)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(filePath);
            var hash = sha.ComputeHash(fs);
            var sb = new StringBuilder(hash.Length * 2);
            foreach (var b in hash)
            {
                sb.Append(b.ToString("x2"));
            }
            return sb.ToString();
        }

        private static bool IsDirectoryWritable(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
            try
            {
                var probe = Path.Combine(dir, $".write-probe-{Guid.NewGuid():N}");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public async Task<ApplyResult> DownloadAndApplyAsync(
            ReleaseInfo release,
            Action<double, string> onProgress,
            Action requestShutdown)
        {
            var workDir = Path.Combine(Path.GetTempPath(), "ClashDualNet-update");
            var zipPath = Path.Combine(workDir, release.AssetName);
            var extractDir = Path.Combine(workDir, "extracted");

            try
            {
                if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
                Directory.CreateDirectory(extractDir);
            }
            catch (Exception ex)
            {
                return new ApplyResult { Success = false, Message = $"创建临时目录失败：{ex.Message}" };
            }

            onProgress(0.0, $"正在下载 {release.AssetName}…");
            var dlErr = await DownloadFileWithFallbackAsync(release.AssetUrl, zipPath, release.AssetName, onProgress).ConfigureAwait(false);
            if (dlErr != null)
            {
                return new ApplyResult { Success = false, Message = $"下载失败：{dlErr}" };
            }

            if (!string.IsNullOrWhiteSpace(release.ChecksumsUrl))
            {
                onProgress(1.0, "正在校验 SHA-256…");
                var (csBody, csErr) = await FetchStringWithFallbackAsync(release.ChecksumsUrl!, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                if (csBody == null)
                {
                    return new ApplyResult { Success = false, Message = $"获取 checksums.txt 失败：{csErr}" };
                }

                string? expectedHash = null;
                foreach (var rawLine in csBody.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = rawLine.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 &&
                        (string.Equals(parts[1], release.AssetName, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(parts[1], "*" + release.AssetName, StringComparison.OrdinalIgnoreCase)))
                    {
                        expectedHash = parts[0].ToLowerInvariant();
                        break;
                    }
                }

                if (expectedHash == null)
                {
                    return new ApplyResult { Success = false, Message = $"checksums.txt 中未找到 {release.AssetName} 的校验值。" };
                }

                var actualHash = ComputeSha256(zipPath);
                if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
                {
                    return new ApplyResult { Success = false, Message = "SHA-256 校验失败，安装包可能已损坏，请重试。" };
                }
            }

            onProgress(1.0, "正在解压安装包…");
            try
            {
                ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
            }
            catch (Exception ex)
            {
                return new ApplyResult { Success = false, Message = $"解压失败：{ex.Message}" };
            }

            var newExe = Path.Combine(extractDir, "ClashDualNet.exe");
            if (!File.Exists(newExe))
            {
                newExe = Directory.GetFiles(extractDir, "*.exe", SearchOption.AllDirectories).FirstOrDefault() ?? "";
            }
            if (string.IsNullOrEmpty(newExe) || !File.Exists(newExe))
            {
                return new ApplyResult { Success = false, Message = "压缩包内未找到 ClashDualNet.exe。" };
            }

            var currentExe = Environment.ProcessPath ?? "";
            if (string.IsNullOrEmpty(currentExe) || !currentExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return new ApplyResult { Success = false, IsWarning = true, Message = $"无法确定当前可执行文件路径，新版已解压到：{extractDir}" };
            }

            var scriptPath = Path.Combine(workDir, "apply-update.cmd");
            var script = @"@echo off
setlocal
set ""OLD_PID=%~1""
set ""NEW_EXE=%~2""
set ""TARGET_EXE=%~3""
set ""WORK_DIR=%~4""
set ""BAK_EXE=%TARGET_EXE%.bak-update""

set /a COUNT=0
:wait_loop
tasklist /FI ""PID eq %OLD_PID%"" 2>nul | find ""%OLD_PID%"" >nul
if errorlevel 1 goto do_replace
set /a COUNT+=1
if %COUNT% GEQ 60 goto do_replace
ping -n 1 127.0.0.1 >nul
goto wait_loop

:do_replace
tasklist /FI ""PID eq %OLD_PID%"" 2>nul | find ""%OLD_PID%"" >nul
if not errorlevel 1 (
  taskkill /PID %OLD_PID% /F >nul 2>&1
  ping -n 2 127.0.0.1 >nul
)
if exist ""%BAK_EXE%"" del /f /q ""%BAK_EXE%"" >nul 2>&1
move /y ""%TARGET_EXE%"" ""%BAK_EXE%"" >nul 2>&1
copy /y ""%NEW_EXE%"" ""%TARGET_EXE%"" >nul 2>&1
if errorlevel 1 (
  if exist ""%BAK_EXE%"" move /y ""%BAK_EXE%"" ""%TARGET_EXE%"" >nul 2>&1
  exit /b 1
)
del /f /q ""%BAK_EXE%"" >nul 2>&1
start """" ""%TARGET_EXE%""
rd /s /q ""%WORK_DIR%"" >nul 2>&1
exit /b 0
";
            try
            {
                File.WriteAllText(scriptPath, script, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                return new ApplyResult { Success = false, Message = $"写入更新脚本失败：{ex.Message}" };
            }

            onProgress(1.0, "正在替换并重启应用…");
            var pid = Process.GetCurrentProcess().Id;
            var args = $"/c \"\"{scriptPath}\" {pid} \"{newExe}\" \"{currentExe}\" \"{workDir}\"\"";
            var targetDir = Path.GetDirectoryName(currentExe);
            bool writable = IsDirectoryWritable(targetDir);

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = args,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                if (writable)
                {
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                }
                else
                {
                    psi.UseShellExecute = true;
                    psi.Verb = "runas";
                }
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                return new ApplyResult { Success = false, Message = $"启动更新脚本失败：{ex.Message}" };
            }

            requestShutdown();
            return new ApplyResult { Success = true, Message = "正在应用更新并重启 ClashDualNet…" };
        }
    }
}
