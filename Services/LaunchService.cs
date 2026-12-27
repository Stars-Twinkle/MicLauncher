using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using MicLauncher.Models;

namespace MicLauncher.Services;

public sealed class LaunchResult
{
    public Process Process { get; set; } = null!;
    public string LogPath { get; set; } = "";
    public string JavaPath { get; set; } = "";
}

public sealed class LaunchService
{
    private readonly ConfigService _config;
    private readonly VersionService _versions;
    private readonly JavaService _java;
    private readonly MicrosoftAuthService _auth;

    public LaunchService(ConfigService config, VersionService versions, JavaService java, MicrosoftAuthService auth)
    {
        _config = config;
        _versions = versions;
        _java = java;
        _auth = auth;
    }

    public async Task<LaunchResult> LaunchAsync(InstalledVersion version, Account account,
        IProgress<string>? status = null, CancellationToken ct = default, ServerAddress? server = null)
    {
        if (account.IsMicrosoft)
        {
            status?.Report("正在检查正版登录状态…");
            try
            {
                await _auth.EnsureFreshAsync(account, ct,
                    () => { try { _config.Save(); } catch (Exception ex) { Log.Warn("保存刷新后的 Microsoft 凭据失败", ex); } })
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not AuthenticationExpiredException)
            {
                // 把 Xbox/XSTS/网络等登录链路失败也统一交给 LaunchWorkflow 弹窗，
                // 让用户选择「更新凭据 / 重新登录 / 取消」，而不是直接抛错逼用户重新登录。
                throw new AuthenticationExpiredException(ex.Message);
            }
            finally
            {
                // 刷新后 access/refresh token 都变了（refresh token 会轮换），必须落盘；
                // 即使 Xbox 后续步骤失败，也要把已轮换的新 refresh token 保留下来。
                try { _config.Save(); } catch (Exception ex) { Log.Warn("保存 Microsoft 登录凭据失败", ex); }
            }
        }

        status?.Report("正在解析游戏版本…");
        var resolved = await _versions.ResolveAsync(version.Id, ct).ConfigureAwait(false);
        var gameDir = await _versions.PrepareGameDirectoryAsync(version, ct).ConfigureAwait(false);
        Directory.CreateDirectory(gameDir);
        Directory.CreateDirectory(Path.Combine(gameDir, "logs"));

        var launchUuid = account.Uuid;
        if (!account.IsMicrosoft)
        {
            try
            {
                if (OfflineSkinService.HasCustomSkin(account))
                {
                    status?.Report("正在准备离线皮肤…");
                    launchUuid = await OfflineSkinService.PrepareAsync(version, account, gameDir).ConfigureAwait(false);
                }
                else
                {
                    await OfflineSkinService.RemoveAsync(gameDir).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("离线皮肤准备失败，将使用默认皮肤", ex);
            }
        }

        if (!File.Exists(resolved.ClientJar))
            throw new FileNotFoundException(
                $"版本核心文件缺失：{resolved.ClientJar}\r\n请在“版本管理”中修复或重新下载此版本。");

        status?.Report("正在选择 Java 运行时…");
        var java = _java.ChooseBest(resolved.JavaMajor, _config.Settings.JavaPath)
                   ?? throw new InvalidOperationException(
                       $"没有找到可用的 Java {resolved.JavaMajor} 运行时。\r\n请安装 Java，或在设置中手动指定 java.exe。");
        if (java.Major < resolved.JavaMajor)
            Log.Warn($"Java {java.Major} 低于推荐版本 {resolved.JavaMajor}，可能影响游戏启动。");

        status?.Report("正在准备本地库…");
        var nativesDir = Path.Combine(resolved.VersionDirectory, "natives");
        ExtractNatives(resolved, nativesDir, ct);

        var classpath = BuildClasspath(resolved);
        var replacements = BuildPlaceholders(resolved, account, launchUuid, gameDir, nativesDir, classpath);
        // 一键进服：1.20+ 的版本 JSON 自带 --quickPlayMultiplayer ${quickPlayMultiplayer} 占位符，
        // 赋值后 BuildGameArguments 会自然带上 --quickPlayMultiplayer "host:port"。
        var quickJoin = server?.ConnectAddress;
        if (!string.IsNullOrWhiteSpace(quickJoin)) replacements["quickPlayMultiplayer"] = quickJoin;
        // 1.20+ 版本 JSON 的 quick play 参数带 features 规则（has_quick_plays_support / is_quick_play_multiplayer 等）。
        // 传入当前启用的 features，才能让 --quickPlayMultiplayer 被保留并真正自动进服。
        var hasQuickJoin = !string.IsNullOrWhiteSpace(quickJoin);
        var features = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["has_quick_plays_support"] = hasQuickJoin,
            ["is_quick_play_multiplayer"] = hasQuickJoin,
            ["is_quick_play_singleplayer"] = false,
            ["is_quick_play_realms"] = false,
            ["is_demo_user"] = false,
            ["has_custom_resolution"] = false,
        };
        if (hasQuickJoin)
        {
            try { Directory.CreateDirectory(Path.Combine(gameDir, "logs")); } catch { }
            replacements["quickPlayPath"] = Path.Combine(gameDir, "logs", "quickplay.log");
        }
        var jvmArgs = BuildJvmArguments(resolved, replacements, nativesDir, features);
        var gameArgs = BuildGameArguments(resolved, replacements, features);
        if (!string.IsNullOrWhiteSpace(quickJoin) && !gameArgs.Contains("--quickPlayMultiplayer"))
        {
            // 1.6.1 ~ 1.19.x：旧版直连参数（1.20 / 23w14a 起被移除）。
            // 没写端口就不带 --port，保留默认端口 / SRV 解析。
            gameArgs.Add("--server");
            gameArgs.Add(server!.Host);
            if (server.ExplicitPort)
            {
                gameArgs.Add("--port");
                gameArgs.Add(server.Port.ToString());
            }
        }

        var logPath = Path.Combine(gameDir, "logs", $"mic-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        var all = new List<string>(jvmArgs);
        if (!jvmArgs.Any(x => x.Equals("-cp", StringComparison.OrdinalIgnoreCase) ||
                              x.Equals("-classpath", StringComparison.OrdinalIgnoreCase)))
        {
            all.Add("-cp");
            all.Add(classpath);
        }

        all.Add(resolved.MainClass);
        all.AddRange(gameArgs);

        var psi = new ProcessStartInfo(java.Path)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = gameDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in all) psi.ArgumentList.Add(arg);

        var safeCommand = SanitizeCommandLine(string.Join(" ", all.Select(QuoteForLog)), account);
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        await File.WriteAllTextAsync(logPath,
            $"MicLauncher {AppInfo.Version}\r\n启动时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n" +
            $"Java：{java.Path}\r\n账户：{account.Name} ({account.KindName})\r\n" +
            $"版本：{resolved.Id}\r\n命令：{safeCommand}\r\n\r\n", Encoding.UTF8, ct).ConfigureAwait(false);

        status?.Report("正在启动 Minecraft…");
        Log.Info($"启动 {resolved.Id}，Java={java.Path}，内存={_config.Settings.MemoryMb}MB");
        var sw = Stopwatch.StartNew();
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var logWriter = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(false)) { AutoFlush = true };
        var logGate = new object();
        void WriteLog(string? line)
        {
            if (line is null) return;
            Log.Game(line);
            lock (logGate)
            {
                try { logWriter.WriteLine(line); } catch { }
            }
        }

        process.OutputDataReceived += (_, e) => WriteLog(e.Data);
        process.ErrorDataReceived += (_, e) => WriteLog(e.Data);
        process.Exited += (_, _) =>
        {
            try
            {
                lock (logGate) logWriter.Dispose();
                Log.Info($"Minecraft 进程退出，代码 {process.ExitCode}，耗时 {sw.Elapsed:hh\\:mm\\:ss}。");
            }
            catch { }
        };

        if (!process.Start())
            throw new InvalidOperationException("无法创建 Java 进程。");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var early = Task.Delay(1600, ct);
        var exit = process.WaitForExitAsync(ct);
        var completed = await Task.WhenAny(early, exit).ConfigureAwait(false);

        // 在 1.6 秒探测窗口内取消时，Task.Delay 会先完成（它被取消）。
        // 不能因此判定"启动成功"：按用户意图取消，并把已经拉起的进程结束掉。
        if (ct.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                Log.Warn("取消启动时结束进程失败", ex);
            }
            ct.ThrowIfCancellationRequested();
        }

        if (completed == exit && process.HasExited)
        {
            var tail = ReadLogTail(logPath, 2600);
            throw new InvalidOperationException(
                $"游戏进程启动后立即退出（代码 {process.ExitCode}）。\r\n\r\n{tail}\r\n完整日志：{logPath}");
        }

        status?.Report("游戏已启动");
        return new LaunchResult { Process = process, LogPath = logPath, JavaPath = java.Path };
    }

    private static string ReadLogTail(string path, int max)
    {
        try
        {
            var text = File.ReadAllText(path);
            return text.Length <= max ? text : text[^max..];
        }
        catch
        {
            return "";
        }
    }

    private static string QuoteForLog(string arg) => arg.Contains(' ') ? $"\"{arg}\"" : arg;

    private static string SanitizeCommandLine(string command, Account account)
    {
        // 旧版本（1.6.x 及更早）参数里可能带会话令牌，绝不能写进 gameDir/logs/mic-*.log（分享日志会泄露会话）：
        //   --accessToken <token> | --accessToken=<token>
        //   --session token:<accessToken>:<uuid> | --session <token>:<uuid> | ${auth_session} 展开后的裸 token
        command = Regex.Replace(command, @"(--accessToken(?:\s+|=))\S+", "$1<redacted>", RegexOptions.IgnoreCase);
        command = Regex.Replace(command, @"(--session(?:\s+|=))\S+", "$1<redacted>", RegexOptions.IgnoreCase);
        command = Regex.Replace(command, @"token:[^:\s]+:[^\s]+", "token:<redacted>:<uuid>", RegexOptions.IgnoreCase);
        // 兜底：若 access token 仍以其它形式（旧版模板直接展开）出现在命令行任意位置，一并抹掉。
        if (account.IsMicrosoft)
        {
            try
            {
                var token = SecretProtector.Unprotect(account.ProtectedAccessToken);
                if (!string.IsNullOrEmpty(token) && token.Length >= 8)
                    command = command.Replace(token, "<redacted>", StringComparison.Ordinal);
            }
            catch
            {
                // 解密失败不影响日志脱敏的其它规则
            }
        }
        return command;
    }

    private string BuildClasspath(ResolvedVersion version)
    {
        var entries = new List<string>();
        foreach (var library in version.Libraries.Where(x => RuleEvaluator.IsAllowed(x.Rules)))
        {
            var artifact = library.Downloads?.Artifact;
            string path;
            if (artifact is not null && !string.IsNullOrWhiteSpace(artifact.Path))
                path = Path.Combine(_versions.LibrariesPath, artifact.Path.Replace('/', '\\'));
            else
                path = Path.Combine(_versions.LibrariesPath, library.MavenPath.Replace('/', '\\'));
            if (!File.Exists(path))
            {
                if (library.Natives is not null) continue;
                throw new FileNotFoundException($"运行库缺失：{path}\r\n请重新安装此版本以补全文件。");
            }
            if (!entries.Contains(path, StringComparer.OrdinalIgnoreCase)) entries.Add(path);
        }

        entries.Add(version.ClientJar);
        return string.Join(";", entries);
    }

    private Dictionary<string, string> BuildPlaceholders(ResolvedVersion version, Account account, string launchUuid,
        string gameDir, string nativesDir, string classpath)
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["auth_player_name"] = account.Name,
            ["version_name"] = version.Id,
            ["game_directory"] = gameDir,
            ["assets_root"] = _versions.AssetsPath,
            ["assets_index_name"] = version.AssetsId,
            ["auth_uuid"] = launchUuid.Replace("-", ""),
            ["auth_access_token"] = account.IsMicrosoft
                ? SecretProtector.Unprotect(account.ProtectedAccessToken)
                : "0",
            ["auth_session"] = account.IsMicrosoft
                ? "token:" + SecretProtector.Unprotect(account.ProtectedAccessToken) + ":" + launchUuid
                : "-",
            ["user_type"] = account.IsMicrosoft ? "msa" : "legacy",
            ["user_properties"] = "{}",
            ["auth_xuid"] = account.Xuid,
            ["clientid"] = ResolveLaunchClientId(account),
            ["version_type"] = version.Type,
            ["natives_directory"] = nativesDir,
            ["classpath"] = classpath,
            ["classpath_separator"] = ";",
            ["library_directory"] = _versions.LibrariesPath,
            ["launcher_name"] = "MicLauncher",
            ["launcher_version"] = AppInfo.Version,
            ["resolution_width"] = "854",
            ["resolution_height"] = "480",
            ["quickPlayPath"] = "",
            ["quickPlaySingleplayer"] = "",
            ["quickPlayMultiplayer"] = "",
            ["quickPlayRealms"] = ""
        };
    }

    private List<string> BuildJvmArguments(ResolvedVersion version, Dictionary<string, string> replacements,
        string nativesDir, IReadOnlyDictionary<string, bool>? features = null)
    {
        var args = new List<string>();
        foreach (var entry in version.JvmArguments)
        {
            if (!RuleEvaluator.IsAllowed(entry.Rules, features)) continue;
            foreach (var raw in entry.Values) args.Add(ReplacePlaceholders(raw, replacements));
        }

        args.RemoveAll(x => x.StartsWith("-Xmx", StringComparison.OrdinalIgnoreCase) ||
                            x.StartsWith("-Xms", StringComparison.OrdinalIgnoreCase) ||
                            x.StartsWith("-Djava.library.path=", StringComparison.OrdinalIgnoreCase));
        args.Insert(0, $"-Xmx{_config.Settings.MemoryMb}M");
        args.Insert(1, $"-Xms{Math.Min(1024, Math.Max(512, _config.Settings.MemoryMb / 4))}M");
        args.Add($"-Djava.library.path={nativesDir}");
        args.Add("-Dminecraft.launcher.brand=MicLauncher");
        args.Add($"-Dminecraft.launcher.version={AppInfo.Version}");
        args.Add("-Dlog4j2.formatMsgNoLookups=true");
        args.Add($"-Dminecraft.launcher.assets={version.AssetsId}");

        if (!string.IsNullOrWhiteSpace(version.LoggingPath) && File.Exists(version.LoggingPath) &&
            version.Logging is not null && !string.IsNullOrWhiteSpace(version.Logging.Argument))
        {
            var loggingArg = version.Logging.Argument.Replace("${path}", version.LoggingPath);
            if (!args.Any(x => x.StartsWith("-Dlog4j.configurationFile=", StringComparison.OrdinalIgnoreCase)))
                args.Add(loggingArg);
        }

        if (!string.IsNullOrWhiteSpace(_config.Settings.JvmArguments))
        {
            foreach (var extra in SplitArguments(_config.Settings.JvmArguments))
                args.Add(extra);
        }

        for (var i = 0; i < args.Count; i++)
            args[i] = Environment.ExpandEnvironmentVariables(args[i]);
        return args;
    }

    /// <summary>
    /// 传给游戏的 <c>--clientId</c>。
    ///
    /// 优先用设置里**当前选中**的 Azure 客户端 ID（设置 → Microsoft 登录），
    /// 账户上记录的只是上次登录时的值，用户可能在设置里换过。
    /// 最后才回退到账户里的记录。
    /// </summary>
    private string ResolveLaunchClientId(Account account)
    {
        var configured = _config.Settings.MsaClientId;
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();

        var fallback = ClientIdCatalog.DefaultClientId;
        if (!string.IsNullOrWhiteSpace(fallback)) return fallback;

        return account.ClientId;
    }

    private List<string> BuildGameArguments(ResolvedVersion version, Dictionary<string, string> replacements,
        IReadOnlyDictionary<string, bool>? features = null)
    {
        // 先把规则过滤后的原始参数摊平，再统一替换，这样才能处理"空值要连标志一起丢掉"。
        var raw = new List<string>();
        if (version.GameArguments.Count > 0)
        {
            foreach (var entry in version.GameArguments)
            {
                if (!RuleEvaluator.IsAllowed(entry.Rules, features)) continue;
                raw.AddRange(entry.Values);
            }
        }
        else if (!string.IsNullOrWhiteSpace(version.MinecraftArguments))
        {
            raw.AddRange(SplitArguments(version.MinecraftArguments));
        }

        var result = new List<string>();
        var lastWasFlag = false;
        foreach (var item in raw)
        {
            var value = ReplacePlaceholders(item, replacements);
            if (value.Length == 0)
            {
                // 占位符替换为空：它多半是某个 --flag 的值。此时必须把前面的标志也移除，
                // 否则会留下孤立的 --clientId / --xuid，把后续参数吞成它的值（参数整体错位）。
                if (lastWasFlag && result.Count > 0) result.RemoveAt(result.Count - 1);
                lastWasFlag = false;
                continue;
            }

            result.Add(value);
            lastWasFlag = value.StartsWith("--", StringComparison.Ordinal);
        }

        return result;
    }

    private static string ReplacePlaceholders(string input, Dictionary<string, string> values)
    {
        return Regex.Replace(input, @"\$\{([^}]+)\}", match =>
            values.TryGetValue(match.Groups[1].Value, out var value) ? value : "");
    }

    private static IEnumerable<string> SplitArguments(string commandLine)
    {
        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var c in commandLine)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }
            }
            else current.Append(c);
        }

        if (current.Length > 0) yield return current.ToString();
    }

    private void ExtractNatives(ResolvedVersion version, string nativesDir, CancellationToken ct)
    {
        Directory.CreateDirectory(nativesDir);
        foreach (var file in Directory.EnumerateFiles(nativesDir))
        {
            ct.ThrowIfCancellationRequested();
            try { File.Delete(file); } catch { }
        }

        foreach (var library in version.Libraries.Where(x => RuleEvaluator.IsAllowed(x.Rules)))
        {
            // Modern manifests list each native classifier as its own library, e.g.
            // org.lwjgl:lwjgl:3.3.3:natives-windows, instead of using a "natives" map.
            var nameParts = library.Name.Split(':');
            var nameClassifier = nameParts.Length > 3 ? nameParts[3].Split('@')[0] : "";
            if (IsWindowsNativeClassifier(nameClassifier))
            {
                var nativePath = library.Downloads?.Artifact?.Path ?? library.MavenPath;
                var path = Path.Combine(_versions.LibrariesPath, nativePath.Replace('/', '\\'));
                if (File.Exists(path))
                    ExtractZip(path, nativesDir, library.Extract?.Exclude ?? new List<string>(), ct);
                continue;
            }

            if (library.Natives is null || !library.Natives.TryGetValue("windows", out var classifier))
                continue;
            classifier = classifier.Replace("${arch}", Environment.Is64BitOperatingSystem ? "64" : "32");
            var native = library.Downloads?.Classifiers != null &&
                         library.Downloads.Classifiers.TryGetValue(classifier, out var info)
                ? info
                : null;
            string legacyPath;
            if (native?.Path is { Length: > 0 })
                legacyPath = Path.Combine(_versions.LibrariesPath, native.Path.Replace('/', '\\'));
            else
                legacyPath = Path.Combine(_versions.LibrariesPath, MavenPathWithClassifier(library.Name, classifier));
            if (!File.Exists(legacyPath)) continue;
            ExtractZip(legacyPath, nativesDir, library.Extract?.Exclude ?? new List<string>(), ct);
        }
    }

    private static bool IsWindowsNativeClassifier(string classifier)
    {
        if (string.IsNullOrWhiteSpace(classifier)) return false;
        if (classifier.Equals("natives-windows", StringComparison.OrdinalIgnoreCase) ||
            classifier.Equals("natives-windows-64", StringComparison.OrdinalIgnoreCase))
            return true;
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 &&
            classifier.Equals("natives-windows-arm64", StringComparison.OrdinalIgnoreCase))
            return true;
        if (RuntimeInformation.ProcessArchitecture == Architecture.X86 &&
            classifier.Equals("natives-windows-x86", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static string MavenPathWithClassifier(string name, string classifier)
    {
        var parts = name.Split(':');
        if (parts.Length < 3) return Library.NameToPath(name);
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        return $"{group}/{artifact}/{version}/{artifact}-{version}-{classifier}.jar".Replace('/', '\\');
    }

    private static void ExtractZip(string zipPath, string targetDir, List<string> excludes, CancellationToken ct)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var name = entry.FullName.Replace('/', '\\');
                if (name.StartsWith("META-INF\\", StringComparison.OrdinalIgnoreCase)) continue;
                if (excludes.Any(x => name.StartsWith(x.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase))) continue;
                var destination = Path.GetFullPath(Path.Combine(targetDir, name));
                if (!destination.StartsWith(Path.GetFullPath(targetDir) + "\\", StringComparison.OrdinalIgnoreCase) &&
                    !destination.Equals(Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, true);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"解压本地库失败：{zipPath}", ex);
        }
    }
}
