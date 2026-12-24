using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace ManagedProbe;

/// <summary>
/// Pure-managed passive FTP client tailored for PS5 ftpsrv.elf (port 2121).
/// Syncs Characters (including .iosoverrides.json), Worlds, Mods, ModConfigs,
/// and Terraria Content between iPad Documents/ and PS5 /data/tmodloader/.
/// </summary>
public static class Ps5FtpSync
{
    private sealed class SimpleFtpClient : IAsyncDisposable
    {
        private readonly string _host;
        private readonly int _port;
        private TcpClient? _ctrl;
        private StreamReader? _reader;
        private StreamWriter? _writer;
        private readonly HashSet<string> _createdDirs = new(StringComparer.Ordinal);

        public SimpleFtpClient(string host, int port)
        {
            _host = host;
            _port = port;
        }

        public async Task ConnectAsync(CancellationToken ct)
        {
            _ctrl = new TcpClient { NoDelay = true };
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            await _ctrl.ConnectAsync(_host, _port, timeoutCts.Token).ConfigureAwait(false);
            var stream = _ctrl.GetStream();
            _reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
            _writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

            var (code, msg) = await ReadResponseAsync(ct).ConfigureAwait(false);
            if (code >= 400) throw new IOException($"FTP welcome error {code}: {msg}");

            await SendAndCheckAsync("USER anonymous", ct).ConfigureAwait(false);
            var (pCode, _) = await CommandAsync("PASS tml@ios", ct).ConfigureAwait(false);
            if (pCode >= 400 && pCode != 502 && pCode != 530)
            {
                // Many PS5 ftpsrv builds accept anonymous after USER without needing PASS.
            }
            await SendAndCheckAsync("TYPE I", ct).ConfigureAwait(false);
        }

        private async Task<(int Code, string Text)> ReadResponseAsync(CancellationToken ct)
        {
            var sb = new StringBuilder();
            int finalCode = 0;
            while (true)
            {
                string? line = await _reader!.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) throw new IOException("FTP control connection closed unexpectedly.");
                sb.AppendLine(line);
                if (line.Length >= 4 && char.IsDigit(line[0]) && char.IsDigit(line[1]) && char.IsDigit(line[2]))
                {
                    if (line[3] == ' ')
                    {
                        finalCode = int.Parse(line.AsSpan(0, 3));
                        break;
                    }
                }
                else if (line.Length == 3 && char.IsDigit(line[0]) && char.IsDigit(line[1]) && char.IsDigit(line[2]))
                {
                    finalCode = int.Parse(line);
                    break;
                }
            }
            return (finalCode, sb.ToString().Trim());
        }

        public async Task<(int Code, string Text)> CommandAsync(string cmd, CancellationToken ct)
        {
            await _writer!.WriteLineAsync(cmd.AsMemory(), ct).ConfigureAwait(false);
            return await ReadResponseAsync(ct).ConfigureAwait(false);
        }

        private async Task SendAndCheckAsync(string cmd, CancellationToken ct)
        {
            var (code, text) = await CommandAsync(cmd, ct).ConfigureAwait(false);
            if (code >= 400) throw new IOException($"FTP '{cmd}' failed ({code}): {text}");
        }

        private async Task<TcpClient> OpenPasvAsync(CancellationToken ct)
        {
            var (code, text) = await CommandAsync("PASV", ct).ConfigureAwait(false);
            if (code != 227) throw new IOException($"PASV failed ({code}): {text}");
            var m = Regex.Match(text, @"\((\d+),(\d+),(\d+),(\d+),(\d+),(\d+)\)");
            if (!m.Success) throw new IOException($"Unparseable PASV response: {text}");
            int port = int.Parse(m.Groups[5].Value) * 256 + int.Parse(m.Groups[6].Value);
            string ip = $"{m.Groups[1].Value}.{m.Groups[2].Value}.{m.Groups[3].Value}.{m.Groups[4].Value}";
            if (ip == "0.0.0.0") ip = _host;

            var data = new TcpClient { NoDelay = true };
            await data.ConnectAsync(ip, port, ct).ConfigureAwait(false);
            return data;
        }

        public async Task EnsureRemoteDirAsync(string remoteDir, CancellationToken ct)
        {
            string norm = "/" + remoteDir.Trim('/');
            if (_createdDirs.Contains(norm)) return;

            string cur = "";
            foreach (string part in norm.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                cur += "/" + part;
                if (_createdDirs.Contains(cur)) continue;
                await CommandAsync($"MKD {cur}", ct).ConfigureAwait(false);
                await CommandAsync($"SITE CHMOD 0777 {cur}", ct).ConfigureAwait(false);
                _createdDirs.Add(cur);
            }
        }

        public async Task<long?> GetRemoteSizeAsync(string remotePath, CancellationToken ct)
        {
            var (code, text) = await CommandAsync($"SIZE {remotePath}", ct).ConfigureAwait(false);
            if (code == 213)
            {
                string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], out long sz)) return sz;
            }
            return null;
        }

        public async Task UploadFileAsync(string localPath, string remotePath, Action<long>? onBytes, CancellationToken ct)
        {
            int lastSlash = remotePath.LastIndexOf('/');
            if (lastSlash > 0)
            {
                await EnsureRemoteDirAsync(remotePath[..lastSlash], ct).ConfigureAwait(false);
            }

            using TcpClient data = await OpenPasvAsync(ct).ConfigureAwait(false);
            var (preCode, preText) = await CommandAsync($"STOR {remotePath}", ct).ConfigureAwait(false);
            if (preCode >= 400) throw new IOException($"STOR {remotePath} failed ({preCode}): {preText}");

            await using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true))
            await using (var ns = data.GetStream())
            {
                byte[] buf = new byte[65536];
                int read;
                while ((read = await fs.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await ns.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    onBytes?.Invoke(read);
                }
                await ns.FlushAsync(ct).ConfigureAwait(false);
            }
            data.Close();

            var (doneCode, doneText) = await ReadResponseAsync(ct).ConfigureAwait(false);
            if (doneCode >= 400) throw new IOException($"STOR complete error ({doneCode}): {doneText}");

            await CommandAsync($"SITE CHMOD 0666 {remotePath}", ct).ConfigureAwait(false);
        }

        public async Task<List<(string Name, bool IsDir, long Size)>> ListDirAsync(string remoteDir, CancellationToken ct)
        {
            var results = new List<(string, bool, long)>();
            var (cwdCode, _) = await CommandAsync($"CWD {remoteDir}", ct).ConfigureAwait(false);
            if (cwdCode >= 400) return results;

            using TcpClient data = await OpenPasvAsync(ct).ConfigureAwait(false);
            var (preCode, _) = await CommandAsync("LIST", ct).ConfigureAwait(false);
            if (preCode >= 400) return results;

            string listing;
            using (var reader = new StreamReader(data.GetStream(), Encoding.UTF8))
            {
                listing = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            }
            data.Close();
            await ReadResponseAsync(ct).ConfigureAwait(false);

            foreach (string rawLine in listing.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.TrimEnd('\r');
                if (line.Length < 10) continue;
                bool isDir = line[0] == 'd';
                // Standard UNIX ls -l format: perms links owner group size mon day time name
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 9) continue;
                long.TryParse(parts[4], out long size);
                int nameIdx = line.IndexOf(parts[7], StringComparison.Ordinal);
                string name = parts.Length == 9 ? parts[8] : string.Join(' ', parts.Skip(8));
                if (name is "." or "..") continue;
                results.Add((name, isDir, size));
            }
            return results;
        }

        public async Task DownloadFileAsync(string remotePath, string localPath, Action<long>? onBytes, CancellationToken ct)
        {
            string? dir = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using TcpClient data = await OpenPasvAsync(ct).ConfigureAwait(false);
            var (preCode, preText) = await CommandAsync($"RETR {remotePath}", ct).ConfigureAwait(false);
            if (preCode >= 400) throw new IOException($"RETR {remotePath} failed ({preCode}): {preText}");

            string tmp = localPath + ".ps5tmp";
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            await using (var ns = data.GetStream())
            {
                byte[] buf = new byte[65536];
                int read;
                while ((read = await ns.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    onBytes?.Invoke(read);
                }
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }
            data.Close();

            var (doneCode, doneText) = await ReadResponseAsync(ct).ConfigureAwait(false);
            if (doneCode >= 400)
            {
                try { File.Delete(tmp); } catch { }
                throw new IOException($"RETR complete error ({doneCode}): {doneText}");
            }
            File.Move(tmp, localPath, overwrite: true);
        }

        public ValueTask DisposeAsync()
        {
            try { _writer?.Dispose(); } catch { }
            try { _reader?.Dispose(); } catch { }
            try { _ctrl?.Close(); } catch { }
            return ValueTask.CompletedTask;
        }
    }

    public static async Task PushToPs5Async(
        string docsDir,
        string host,
        int port,
        string mode,
        Action<string> log,
        Action<double, string> onProgress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("Please enter your PS5 IP address.");

        string remoteBase = "/data/tmodloader";
        var jobs = new List<(string Local, string Remote, bool SkipIfSameSize)>();

        void AddDir(string localRoot, string remoteRoot, bool skipSameSize)
        {
            if (!Directory.Exists(localRoot)) return;
            foreach (string file in Directory.EnumerateFiles(localRoot, "*", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(file);
                if (name.StartsWith(".", StringComparison.Ordinal) || name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
                    continue;
                string rel = Path.GetRelativePath(localRoot, file).Replace('\\', '/');
                jobs.Add((file, $"{remoteRoot}/{rel}", skipSameSize));
            }
        }

        void AddSingleFile(string localFile, string remoteFile, bool skipSameSize)
        {
            if (File.Exists(localFile))
            {
                jobs.Add((localFile, remoteFile, skipSameSize));
            }
        }

        string tmlDir = Path.Combine(docsDir, "tModLoader");
        // iPad saves may live under Documents/tModLoader/Players or Documents/My Games/Terraria/tModLoader/Players
        string[] playerDirs =
        {
            Path.Combine(tmlDir, "Players"),
            Path.Combine(docsDir, "My Games", "Terraria", "tModLoader", "Players"),
        };
        string[] worldDirs =
        {
            Path.Combine(tmlDir, "Worlds"),
            Path.Combine(docsDir, "My Games", "Terraria", "tModLoader", "Worlds"),
        };
        string[] modDirs =
        {
            Path.Combine(tmlDir, "Mods"),
            Path.Combine(docsDir, "My Games", "Terraria", "tModLoader", "Mods"),
        };
        string[] configDirs =
        {
            Path.Combine(tmlDir, "ModConfigs"),
            Path.Combine(docsDir, "My Games", "Terraria", "tModLoader", "ModConfigs"),
        };

        if (mode is "saves" or "full")
        {
            foreach (string d in playerDirs) AddDir(d, $"{remoteBase}/tModLoader/Players", skipSameSize: false);
            foreach (string d in worldDirs) AddDir(d, $"{remoteBase}/tModLoader/Worlds", skipSameSize: false);
            AddSingleFile(Path.Combine(tmlDir, "config.json"), $"{remoteBase}/tModLoader/config.json", skipSameSize: false);
        }
        if (mode is "mods" or "full")
        {
            foreach (string d in modDirs) AddDir(d, $"{remoteBase}/tModLoader/Mods", skipSameSize: true);
            foreach (string d in configDirs) AddDir(d, $"{remoteBase}/tModLoader/ModConfigs", skipSameSize: false);
        }
        if (mode == "full")
        {
            AddDir(Path.Combine(docsDir, "Terraria", "Content"), $"{remoteBase}/Terraria/Content", skipSameSize: true);
            AddSingleFile(Path.Combine(docsDir, "steam_session.json"), $"{remoteBase}/steam_session.json", skipSameSize: false);
        }

        if (jobs.Count == 0)
        {
            throw new InvalidOperationException($"No files found locally for export mode '{mode}'.");
        }

        // Deduplicate by remote path (keep last/most recent)
        var dedup = new Dictionary<string, (string Local, string Remote, bool Skip)>(StringComparer.Ordinal);
        foreach (var j in jobs) dedup[j.Remote] = j;
        var list = dedup.Values.ToList();

        long totalBytes = list.Sum(x => new FileInfo(x.Local).Length);
        log($"[PS5Sync] Connecting to PS5 FTP {host}:{port} ({list.Count} files, {totalBytes / (1024.0 * 1024.0):F1} MiB)...");
        onProgress(0.01, $"Connecting to PS5 {host}:{port}...");

        await using var ftp = new SimpleFtpClient(host.Trim(), port);
        await ftp.ConnectAsync(ct).ConfigureAwait(false);
        await ftp.EnsureRemoteDirAsync(remoteBase, ct).ConfigureAwait(false);

        long doneBytes = 0;
        int uploaded = 0;
        int skipped = 0;

        for (int i = 0; i < list.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (local, remote, skipSame) = list[i];
            long fsize = new FileInfo(local).Length;
            string shortName = Path.GetFileName(local);

            if (skipSame)
            {
                long? rsize = await ftp.GetRemoteSizeAsync(remote, ct).ConfigureAwait(false);
                if (rsize.HasValue && rsize.Value == fsize)
                {
                    skipped++;
                    doneBytes += fsize;
                    double fracSkip = totalBytes > 0 ? (double)doneBytes / totalBytes : (double)(i + 1) / list.Count;
                    onProgress(fracSkip, $"[{i + 1}/{list.Count}] Skipped {shortName}");
                    continue;
                }
            }

            onProgress(totalBytes > 0 ? (double)doneBytes / totalBytes : (double)i / list.Count,
                $"[{i + 1}/{list.Count}] Uploading {shortName}...");
            await ftp.UploadFileAsync(local, remote, n =>
            {
                doneBytes += n;
                double frac = totalBytes > 0 ? Math.Min(0.99, (double)doneBytes / totalBytes) : (double)i / list.Count;
                onProgress(frac, $"[{i + 1}/{list.Count}] {shortName} ({doneBytes / (1024.0 * 1024.0):F1}/{totalBytes / (1024.0 * 1024.0):F1} MiB)");
            }, ct).ConfigureAwait(false);
            uploaded++;
        }

        string summary = $"PS5 export done! Uploaded {uploaded}, skipped {skipped} ({totalBytes / (1024.0 * 1024.0):F1} MiB)";
        log($"[PS5Sync] {summary}");
        onProgress(1.0, summary);
    }

    public static async Task PullSavesFromPs5Async(
        string docsDir,
        string host,
        int port,
        Action<string> log,
        Action<double, string> onProgress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("Please enter your PS5 IP address.");

        string tmlDir = Path.Combine(docsDir, "tModLoader");
        log($"[PS5Sync] Connecting to PS5 FTP {host}:{port} to pull Players & Worlds...");
        onProgress(0.05, $"Connecting to PS5 {host}:{port}...");

        await using var ftp = new SimpleFtpClient(host.Trim(), port);
        await ftp.ConnectAsync(ct).ConfigureAwait(false);

        int count = 0;
        foreach (string sub in new[] { "Players", "Worlds" })
        {
            string rDir = $"/data/tmodloader/tModLoader/{sub}";
            string lDir = Path.Combine(tmlDir, sub);
            var entries = await ftp.ListDirAsync(rDir, ct).ConfigureAwait(false);
            foreach (var (name, isDir, size) in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (isDir) continue;
                onProgress(0.5, $"Downloading {sub}/{name}...");
                await ftp.DownloadFileAsync($"{rDir}/{name}", Path.Combine(lDir, name), null, ct).ConfigureAwait(false);
                count++;
                log($"[PS5Sync] Pulled {sub}/{name} ({size} bytes)");
            }
        }

        string summary = $"Pulled {count} save files from PS5!";
        log($"[PS5Sync] {summary}");
        onProgress(1.0, summary);
    }
}
