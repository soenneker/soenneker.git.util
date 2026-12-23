using Soenneker.Extensions.Configuration;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Utils.Retry;
using Soenneker.Git.Util.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.Path.Abstract;
using Soenneker.Utils.Process.Abstract;
using Soenneker.Utils.Paths.Resources.Abstract;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Soenneker.Asyncs.Semaphores;
using System.Threading.Tasks;
using Soenneker.Utils.Random;
using Soenneker.Utils.Runtime;

using RepositoryEntries = System.IO.Enumeration.FileSystemEnumerable<(string Root, System.Threading.Tasks.ValueTask<bool> IsRepository)>;

namespace Soenneker.Git.Util;

public sealed partial class GitUtil : IGitUtil
{
    private static readonly Action<ILogger, string, string, Exception?> _logSwitched =
        LoggerMessage.Define<string, string>(LogLevel.Information, default, "Switched {Dir} to remote branch '{Branch}'");
    private static readonly Action<ILogger, string, string, Exception?> _logClone =
        LoggerMessage.Define<string, string>(LogLevel.Information, default, "Cloning {Uri} into {Dir} ...");
    private static readonly Action<ILogger, string, Exception?> _logCloned =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Finished cloning {Uri}");
    private static readonly Action<ILogger, string, Exception?> _logPulled =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "Pulled latest changes for {Dir}", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string, Exception?> _logScan =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "Scanning for git repositories under {Root}", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string, Exception?> _logRemovedLock =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Removed stale index lock {Path}", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string, Exception?> _logCollect =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Garbage collecting {Dir}...");
    private static readonly Action<ILogger, string, string, string, Exception?> _logCommand =
        LoggerMessage.Define<string, string, string>(LogLevel.Information, default, "[git] {GitBinary} {Arguments} (cwd: {Cwd})");
    private static readonly Action<ILogger, string, Exception?> _logNoChanges =
        LoggerMessage.Define<string>(LogLevel.Information, default, "No changes detected in {Dir}");
    private static readonly Action<ILogger, string, Exception?> _logFetched =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Fetched {Dir}");
    private static readonly Action<ILogger, string, Exception?> _logNoLocalChanges =
        LoggerMessage.Define<string>(LogLevel.Information, default, "No local changes to commit in {Dir}");
    private static readonly Action<ILogger, string, Exception?> _logPushed =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Successfully pushed to {Dir}");

    private readonly string _configToken;
    private readonly string _configName;
    private readonly string _configEmail;
    private readonly string _defaultBranch;
    private readonly bool _logGitCommands;
    private readonly string _pullArguments;
    private readonly string _mergeBaseArguments;
    private readonly string _checkoutArguments;
    private readonly Dictionary<string, string> _defaultCommitEnvironment;

    private readonly ILogger<GitUtil> _logger;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IProcessUtil _processUtil;
    private readonly IPathUtil _pathUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IResourcesPathUtil _resourcesPathUtil;

    private readonly string _gitBinaryRelativePath;
    private readonly AsyncSemaphore _gitBinaryPathLock = new(1);
    private string? _gitBinaryPath;
    private readonly RetryPolicy _retry429;

    private static readonly int _defaultMaxParallelism = Math.Min(Environment.ProcessorCount, 8);

    private const string _gitTerminalPromptKey = "GIT_TERMINAL_PROMPT";
    private const string _gitTerminalPromptValue = "0";

    private static readonly Dictionary<string, string> _defaultGitEnvironment = new(1, StringComparer.Ordinal)
    {
        [_gitTerminalPromptKey] = _gitTerminalPromptValue
    };

    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _authEnvironmentCache = new(StringComparer.Ordinal);

    public GitUtil(IConfiguration config, ILogger<GitUtil> logger, IDirectoryUtil directoryUtil, IProcessUtil processUtil, IPathUtil pathUtil,
        IFileUtil fileUtil)
        : this(config, logger, directoryUtil, processUtil, pathUtil, fileUtil, new Soenneker.Utils.Paths.Resources.ResourcesPathUtil(directoryUtil))
    {
    }

    public GitUtil(IConfiguration config, ILogger<GitUtil> logger, IDirectoryUtil directoryUtil, IProcessUtil processUtil, IPathUtil pathUtil,
        IFileUtil fileUtil, IResourcesPathUtil resourcesPathUtil)
    {
        _logger = logger;
        _directoryUtil = directoryUtil;
        _processUtil = processUtil;
        _pathUtil = pathUtil;
        _fileUtil = fileUtil;
        _resourcesPathUtil = resourcesPathUtil;

        // Capture config once – avoids mid-run reload surprises
        _configToken = config.GetStringStrict("Git:Token");
        _configName = config.GetStringStrict("Git:Name");
        _configEmail = config.GetStringStrict("Git:Email");
        _defaultBranch = config.GetValue<string>("Git:DefaultBranch") ?? "main";
        _logGitCommands = config.GetValue<bool>("Git:Log");

        _pullArguments = $"pull origin {_defaultBranch}";
        _mergeBaseArguments = $"merge-base --is-ancestor HEAD origin/{_defaultBranch}";
        _checkoutArguments = $"checkout -B {_defaultBranch} origin/{_defaultBranch}";
        _defaultCommitEnvironment = CreateCommitEnvironment(_configName, _configEmail);

        _gitBinaryRelativePath = RuntimeUtil.IsWindows()
            ? Path.Join("win-x64", "git", "cmd", "git.exe")
            : Path.Join("linux-x64", "git", "git.sh");

        _retry429 = new RetryPolicy(5, Backoff.Custom(static attempt =>
            TimeSpan.FromSeconds(1 << attempt) + TimeSpan.FromMilliseconds(RandomUtil.Next(0, 500))))
        {
            ShouldRetry = static ex => ex is InvalidOperationException &&
                (ex.Message.Contains("429", StringComparison.OrdinalIgnoreCase) ||
                 ex.Message.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase) ||
                 ex.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase)),
            OnRetry = retry =>
            {
                _logger.LogWarning("Git rate limit detected – retry #{Attempt} in {Delay:n1}s", retry.AttemptNumber + 1, retry.Delay.TotalSeconds);
                return default;
            }
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ParallelOptions CreateParallelOptions(CancellationToken cancellationToken, int? maxParallelism)
    {
        return new ParallelOptions
        {
            MaxDegreeOfParallelism = GetMaxParallelism(maxParallelism),
            CancellationToken = cancellationToken
        };
    }

    private static int GetMaxParallelism(int? maxParallelism)
    {
        if (maxParallelism is <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxParallelism), maxParallelism, "Maximum parallelism must be greater than zero.");

        return maxParallelism ?? _defaultMaxParallelism;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Dictionary<string, string> GetAuthEnvCached(string? token)
    {
        token ??= _configToken ?? throw new InvalidOperationException("A token is required but none was provided.");

        return _authEnvironmentCache.GetOrAdd(token, static t => new Dictionary<string, string>(capacity: 5, StringComparer.Ordinal)
        {
            [_gitTerminalPromptKey] = _gitTerminalPromptValue,
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = "http.https://github.com/.extraheader",
            ["GIT_CONFIG_VALUE_0"] = "Authorization: Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("x-access-token:" + t)),
            ["GIT_ASKPASS"] = ""
        });
    }

    private static Dictionary<string, string> CreateCommitEnvironment(string name, string email)
    {
        return new Dictionary<string, string>(capacity: 5, StringComparer.Ordinal)
        {
            ["GIT_AUTHOR_NAME"] = name,
            ["GIT_AUTHOR_EMAIL"] = email,
            ["GIT_COMMITTER_NAME"] = name,
            ["GIT_COMMITTER_EMAIL"] = email,
            [_gitTerminalPromptKey] = _gitTerminalPromptValue
        };
    }

    public ValueTask<List<string>> Run(string arguments, string? workingDirectory = null, Dictionary<string, string>? env = null, bool log = true,
        CancellationToken cancellationToken = default)
    {
        string? cached = Volatile.Read(ref _gitBinaryPath);
        return cached is null
            ? RunAfterInitialization(arguments, workingDirectory, env, log, cancellationToken)
            : StartGit(cached, arguments, workingDirectory, env, log, cancellationToken);
    }

    private async ValueTask<List<string>> RunAfterInitialization(string arguments, string? workingDirectory, Dictionary<string, string>? env,
        bool log, CancellationToken cancellationToken)
    {
        string path = await GetGitBinaryPath(cancellationToken).NoSync();
        return await StartGit(path, arguments, workingDirectory, env, log, cancellationToken).NoSync();
    }

    private ValueTask<List<string>> StartGit(string gitBinaryPath, string arguments, string? workingDirectory, Dictionary<string, string>? env,
        bool log, CancellationToken cancellationToken)
    {
        if (_logGitCommands && log)
            _logCommand(_logger, gitBinaryPath, arguments, workingDirectory ?? "<null>", null);

        Dictionary<string, string>? actualEnv = env;

        if (env is null)
            actualEnv = _defaultGitEnvironment;
        else if (!env.ContainsKey(_gitTerminalPromptKey))
        {
            actualEnv = new Dictionary<string, string>(env.Count + 1, StringComparer.Ordinal);

            foreach (KeyValuePair<string, string> pair in env)
            {
                actualEnv[pair.Key] = pair.Value;
            }

            actualEnv[_gitTerminalPromptKey] = _gitTerminalPromptValue;
        }

        return _processUtil.Start(gitBinaryPath, workingDirectory, arguments, environmentalVars: actualEnv, log: log, cancellationToken: cancellationToken);
    }

    private async ValueTask<string> GetGitBinaryPath(CancellationToken cancellationToken)
    {
        using SemaphoreLease lease = await _gitBinaryPathLock.Acquire(cancellationToken).NoSync();
        string? cached = _gitBinaryPath;
        if (cached is not null)
            return cached;

        cached = await _resourcesPathUtil.GetResourceFilePath(_gitBinaryRelativePath, cancellationToken).NoSync();
        Volatile.Write(ref _gitBinaryPath, cached);
        return cached;
    }

    private async ValueTask ForEachRepo(List<string> repos, bool parallel, int? maxParallelism, CancellationToken ct, Func<string, CancellationToken, ValueTask> action)
    {
        // Use cancellation to stop discovery/scheduling, but never force-cancel an operation after it
        // starts mutating a repository. Abruptly killing Git can strand index, ref, pack, or GC locks.
        if (parallel && repos.Count > 1 && GetMaxParallelism(maxParallelism) > 1)
        {
            await Parallel.ForEachAsync(repos, CreateParallelOptions(ct, maxParallelism), (repo, _) => action(repo, CancellationToken.None))
                          .NoSync();

            return;
        }

        foreach (string repo in repos)
        {
            ct.ThrowIfCancellationRequested();
            await action(repo, CancellationToken.None)
                .NoSync();
        }
    }

    public async ValueTask SwitchToRemoteBranch(string directory, string? token = null, CancellationToken cancellationToken = default)
    {
        try
        {
            Dictionary<string, string> env = GetAuthEnvCached(token);

            await Run("fetch origin --filter=blob:none --prune", directory, env: env, cancellationToken: cancellationToken)
                .NoSync();

            if (await HasWorkingTreeChanges(directory, cancellationToken).NoSync())
                throw new InvalidOperationException($"Refusing to switch {directory} because it contains working-tree changes.");

            await Run(_mergeBaseArguments, directory, log: false, cancellationToken: cancellationToken)
                .NoSync();

            await Run(_checkoutArguments, directory, cancellationToken: cancellationToken)
                .NoSync();

            _logSwitched(_logger, directory, _defaultBranch, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not switch to remote branch for {Dir}", directory);
            throw;
        }
    }

    public async ValueTask<bool> IsRepositoryDirty(string directory, CancellationToken cancellationToken = default)
    {
        try
        {
            // Git reports +0 -0 for equal tips and +? -? for different tips without walking the commit graph.
            const string status = "--no-optional-locks -c safe.directory=* status --porcelain=v2 --branch --no-ahead-behind --no-renames";
            List<string> lines = await Run(status, directory, log: false, cancellationToken: cancellationToken)
                .NoSync();

            foreach (string line in lines)
            {
                ReadOnlySpan<char> value = line.AsSpan();
                if (value.IsEmpty)
                    continue;

                if (value[0] != '#')
                    return true;

                const string branchAheadBehindPrefix = "# branch.ab ";
                if (!value.StartsWith(branchAheadBehindPrefix, StringComparison.Ordinal))
                    continue;

                ReadOnlySpan<char> aheadBehind = value[branchAheadBehindPrefix.Length..];
                if (aheadBehind is not "+0 -0")
                    return true;
            }

            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not determine repository status for {Dir}", directory);
            throw;
        }
    }

    public async ValueTask<bool> IsRepository(string directory, CancellationToken cancellationToken = default)
    {
        try
        {
            List<string> output = await Run("rev-parse --is-inside-work-tree", directory, log: false, cancellationToken: cancellationToken)
                .NoSync();
            return output.Count > 0 && output[0]
                                       .Trim()
                                       .Equals("true", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public async ValueTask Clone(string uri, string directory, string? token = null, bool shallow = false, CancellationToken cancellationToken = default)
    {
        _logClone(_logger, uri, directory, null);

        try
        {
            Dictionary<string, string> env = GetAuthEnvCached(token);

            string args = shallow
                ? $"clone --filter=blob:none --depth=1 \"{uri}\" \"{directory}\""
                : $"clone \"{uri}\" \"{directory}\"";

            await Run(args, env: env, cancellationToken: cancellationToken)
                .NoSync();
            _logCloned(_logger, uri, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not clone {Uri} into {Dir}", uri, directory);
            throw;
        }
    }

    public async ValueTask<string> CloneToTempDirectory(string uri, string? token = null, CancellationToken cancellationToken = default)
    {
        string dir = await _directoryUtil.CreateTempDirectory(cancellationToken)
                                         .NoSync();

        try
        {
            await Clone(uri, dir, token, true, cancellationToken)
                .NoSync();
            return dir;
        }
        catch
        {
            try
            {
                await _directoryUtil.Delete(dir, cancellationToken)
                                    .NoSync();
            }
            catch
            {
                /* ignored */
            }

            throw;
        }
    }

    public async ValueTask Pull(string directory, string? token = null, CancellationToken cancellationToken = default)
    {
        try
        {
            Dictionary<string, string> env = GetAuthEnvCached(token);

            await Run(_pullArguments, directory, env: env, cancellationToken: cancellationToken)
                .NoSync();
            if (_logger.IsEnabled(LogLevel.Debug))
                _logPulled(_logger, directory, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not pull in {Dir}", directory);
            throw;
        }
    }

    public async ValueTask Commit(string directory, string message, string? name = null, string? email = null, CancellationToken cancellationToken = default)
    {
        await TryCommit(directory, message, name, email, cancellationToken)
            .NoSync();
    }

    private async ValueTask<bool> TryCommit(string directory, string message, string? name, string? email, CancellationToken cancellationToken)
    {
        name ??= _configName;
        email ??= _configEmail;

        try
        {
            await Run("add -A", directory, cancellationToken: cancellationToken)
                .NoSync();

            bool hasStagedChanges = await HasStagedChanges(directory, cancellationToken)
                .NoSync();
            if (!hasStagedChanges)
            {
                _logNoChanges(_logger, directory, null);
                return false;
            }

            Dictionary<string, string> env = string.Equals(name, _configName, StringComparison.Ordinal) &&
                                             string.Equals(email, _configEmail, StringComparison.Ordinal)
                ? _defaultCommitEnvironment
                : CreateCommitEnvironment(name, email);

            string msgFile = await _pathUtil.GetRandomTempFilePath(".tmp", cancellationToken)
                                            .NoSync();
            await _fileUtil.Write(msgFile, message, true, cancellationToken)
                           .NoSync();

            try
            {
                await Run($"commit -F \"{msgFile}\"", directory, env: env, cancellationToken: cancellationToken)
                    .NoSync();

                return true;
            }
            finally
            {
                await _fileUtil.TryDeleteIfExists(msgFile, true, cancellationToken)
                               .NoSync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not commit in {Dir}", directory);
            throw;
        }
    }

    public async ValueTask<bool> HasStagedChanges(string directory, CancellationToken cancellationToken = default)
    {
        try
        {
            await Run("diff --cached --quiet --no-renames", directory, log: false, cancellationToken: cancellationToken)
                .NoSync();
            return false;
        }
        catch
        {
            // Assumes your process util throws on non-zero exit code.
            return true;
        }
    }

    public async ValueTask<bool> HasWorkingTreeChanges(string directory, CancellationToken cancellationToken = default)
    {
        try
        {
            List<string> output = await Run("--no-optional-locks -c safe.directory=* status --porcelain --no-renames", directory, log: false, cancellationToken: cancellationToken)
                .NoSync();
            return output.Count > 0;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not determine working tree status for {Dir}", directory);
            throw;
        }
    }

    public async ValueTask Push(string directory, string token, CancellationToken cancellationToken = default)
    {
        try
        {
            Dictionary<string, string> env = GetAuthEnvCached(token);

            const string pushCmd = "-c credential.helper= -c core.askPass= push origin HEAD";

            await _retry429.RunAsync(ct => Run(pushCmd, directory, env: env, log: false, cancellationToken: ct), cancellationToken).NoSync();

            _logPushed(_logger, directory, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not push in {Dir}", directory);
            throw;
        }
    }

    public async ValueTask AddIfNotExists(string directory, string relativeOrAbsolutePath, CancellationToken cancellationToken = default)
    {
        string full = Path.IsPathRooted(relativeOrAbsolutePath) ? relativeOrAbsolutePath : Path.GetFullPath(Path.Combine(directory, relativeOrAbsolutePath));

        // Cheap escape check: if the relative path escapes root (".."), reject
        string rel = Path.GetRelativePath(directory, full);

        if (Path.IsPathRooted(rel) || (rel.Length >= 2 && rel[0] == '.' && rel[1] == '.' &&
                                       (rel.Length == 2 || rel[2] == Path.DirectorySeparatorChar || rel[2] == Path.AltDirectorySeparatorChar)))
        {
            throw new InvalidOperationException("File is outside the repository root.");
        }

        rel = rel.Replace('\\', '/'); // normalize for git pathspec

        // Non-erroring check: returns 0 lines if not tracked
        List<string> listed = await Run($"ls-files --cached -- \"{rel}\"", directory, log: false, cancellationToken: cancellationToken)
            .NoSync();
        if (listed.Count > 0)
            return;

        if (!await _fileUtil.Exists(full, cancellationToken)
                            .NoSync())
            throw new FileNotFoundException("File not found in working tree", full);

        await Run($"add -- \"{rel}\"", directory, cancellationToken: cancellationToken)
            .NoSync();
    }

    public async ValueTask Fetch(string directory, string? token = null, CancellationToken cancellationToken = default)
    {
        try
        {
            Dictionary<string, string> env = GetAuthEnvCached(token);

            await Run("fetch origin --filter=blob:none --prune", directory, env: env, cancellationToken: cancellationToken)
                .NoSync();
            _logFetched(_logger, directory, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not fetch in {Dir}", directory);
            throw;
        }
    }

    public async ValueTask<List<string>> GetAllGitRepositoriesRecursively(string directory, CancellationToken cancellationToken = default, int? maxParallelism = null)
    {
        int degreeOfParallelism = GetMaxParallelism(maxParallelism);
        if (_logger.IsEnabled(LogLevel.Debug))
            _logScan(_logger, directory, null);

        var result = new List<string>();

        if (string.IsNullOrWhiteSpace(directory) || !await _directoryUtil.Exists(directory, cancellationToken))
            return result;

        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive
        };

        var pending = new Queue<string>();
        pending.Enqueue(Path.GetFullPath(directory));
        // With one worker, scan the root directly on Windows. Keep the initial directory-by-directory
        // checks on case-sensitive systems before merging results with the case-insensitive comparer.
        int partitionTarget = degreeOfParallelism == 1 && RuntimeUtil.IsWindows()
            ? 1
            : (int)Math.Min(int.MaxValue, (long)degreeOfParallelism * 4);

        FileSystemEnumerable<(string? Child, ValueTask<bool> IsRepository)>.FindTransform classify =
            (ref FileSystemEntry e) => IsGitControlPath(ref e)
                ? (null, IsValidGitControlPath(ref e, cancellationToken))
                : (e.ToFullPath(), default);

        // Split near the root first. Each remaining subtree can then be scanned independently without
        // synchronizing for every directory or filesystem entry.
        while (pending.Count > 0 && pending.Count < partitionTarget)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string currentDirectory = pending.Dequeue();

            var entries = new FileSystemEnumerable<(string? Child, ValueTask<bool> IsRepository)>(currentDirectory, classify, opts)
            {
                ShouldIncludePredicate = static (ref FileSystemEntry e) => e.IsDirectory || IsGitControlPath(ref e)
            };

            bool foundRepository = false;
            foreach (var (child, isRepository) in entries)
            {
                if (child is not null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pending.Enqueue(child);
                }
                else if (await isRepository.NoSync() && !foundRepository)
                {
                    result.Add(currentDirectory);
                    foundRepository = true;
                }
            }
        }

        if (pending.Count == 0)
            return result;

        opts.RecurseSubdirectories = true;
        bool sequential = degreeOfParallelism == 1 || pending.Count == 1;
        ConcurrentQueue<string>? discovered = sequential ? null : new();
        HashSet<string>? seen = null;

        void AddRepository(string root)
        {
            seen ??= new HashSet<string>(result, StringComparer.OrdinalIgnoreCase);
            if (seen.Add(root)) result.Add(root);
        }

        // Check cancellation even while traversing subtrees that contain no repositories.
        RepositoryEntries.FindPredicate shouldRecurse = (ref FileSystemEntry entry) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return !IsGitControlPath(ref entry);
        };

        RepositoryEntries.FindTransform transform =
            (ref FileSystemEntry e) => (e.Directory.ToString(), IsValidGitControlPath(ref e, cancellationToken));

        async ValueTask Scan(string seed, CancellationToken ct)
        {
            var entries = new RepositoryEntries(seed, transform, opts)
            {
                ShouldIncludePredicate = IsGitControlPath,
                ShouldRecursePredicate = shouldRecurse
            };

            foreach (var (root, isRepository) in entries)
            {
                if (await isRepository.NoSync())
                {
                    if (discovered is null) AddRepository(root);
                    else discovered.Enqueue(root);
                }

                ct.ThrowIfCancellationRequested();
            }
        }

        if (sequential)
        {
            foreach (string seed in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Scan(seed, cancellationToken).NoSync();
            }
        }
        else
        {
            await Parallel.ForEachAsync(pending, CreateParallelOptions(cancellationToken, maxParallelism), Scan).NoSync();
        }

        if (discovered is not null)
            while (discovered.TryDequeue(out string? repo))
                AddRepository(repo);

        return result;
    }

    private static bool IsGitControlPath(ref FileSystemEntry entry) => entry.FileName.Equals(".git", StringComparison.OrdinalIgnoreCase);

    private ValueTask<bool> IsValidGitControlPath(ref FileSystemEntry entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (entry.IsDirectory)
            return _fileUtil.Exists(Path.Join(entry.Directory, entry.FileName, "HEAD"), cancellationToken);

        return ValueTask.FromResult(IsGitFile(entry.ToFullPath()));
    }

    private bool IsGitFile(string gitPath)
    {
        try
        {
            Span<byte> buf = stackalloc byte[7];
            using FileStream stream = _fileUtil.OpenRead(gitPath, log: false);
            // Read only the signature without allocating the stream's full read buffer.
            int read = RandomAccess.Read(stream.SafeFileHandle, buf, 0);
            if (read < 7)
                return false;

            return (buf[0] | 0x20) == (byte)'g' && (buf[1] | 0x20) == (byte)'i' && (buf[2] | 0x20) == (byte)'t' && (buf[3] | 0x20) == (byte)'d' &&
                   (buf[4] | 0x20) == (byte)'i' && (buf[5] | 0x20) == (byte)'r' && buf[6] == (byte)':';
        }
        catch
        {
            return false;
        }
    }

    public async ValueTask<List<string>> GetAllDirtyRepositories(string directory, CancellationToken cancellationToken = default, int? maxParallelism = null)
    {
        List<string> repos = await GetAllGitRepositoriesRecursively(directory, cancellationToken, maxParallelism)
            .NoSync();
        if (repos.Count <= 1 || GetMaxParallelism(maxParallelism) == 1)
        {
            var count = 0;
            for (var i = 0; i < repos.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await IsRepositoryDirty(repos[i], cancellationToken).NoSync())
                    repos[count++] = repos[i];
            }

            repos.RemoveRange(count, repos.Count - count);
            return repos;
        }

        // Every slot is written before a successful scan completes. Failed scans never read the buffer.
        bool[] dirty = ArrayPool<bool>.Shared.Rent(repos.Count);
        try
        {
            await Parallel.ForAsync(0, repos.Count, CreateParallelOptions(cancellationToken, maxParallelism), async (index, ct) =>
            {
                dirty[index] = await IsRepositoryDirty(repos[index], ct).NoSync();
            }).NoSync();

            var count = 0;
            for (var i = 0; i < repos.Count; i++)
            {
                if (dirty[i])
                    repos[count++] = repos[i];
            }

            repos.RemoveRange(count, repos.Count - count);
            return repos;
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(dirty);
        }
    }

    public async ValueTask CommitAndPush(string directory, string message, string token, string? name = null, string? email = null,
        CancellationToken cancellationToken = default)
    {
        if (!await TryCommit(directory, message, name, email, cancellationToken)
                .NoSync())
        {
            _logNoLocalChanges(_logger, directory, null);
            return;
        }

        await Push(directory, token, cancellationToken)
            .NoSync();
    }
}
