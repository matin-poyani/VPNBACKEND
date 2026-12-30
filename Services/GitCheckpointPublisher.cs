using System.Diagnostics;

namespace WeaveNode.Services;

public sealed class GitCheckpointPublisher
{
    private readonly string _repositoryRoot;
    private readonly string _branch;
    private readonly int _maximumConfigurationsBetweenPushes;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _pendingPaths = new(StringComparer.Ordinal);
    private int _pendingConfigurations;

    public GitCheckpointPublisher(
        string repositoryRoot,
        string branch,
        int maximumConfigurationsBetweenPushes = 1)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot))
            throw new ArgumentException("Repository root is required.", nameof(repositoryRoot));
        if (string.IsNullOrWhiteSpace(branch) ||
            branch.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_' and not '/' and not '.'))
            throw new ArgumentException("Checkpoint branch contains invalid characters.", nameof(branch));
        if (maximumConfigurationsBetweenPushes is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(maximumConfigurationsBetweenPushes));

        _repositoryRoot = Path.GetFullPath(repositoryRoot);
        _branch = branch;
        _maximumConfigurationsBetweenPushes = maximumConfigurationsBetweenPushes;
    }

    public static GitCheckpointPublisher? CreateFromEnvironment()
    {
        var branch = Environment.GetEnvironmentVariable("VPN_CHECKPOINT_BRANCH");
        if (string.IsNullOrWhiteSpace(branch))
            return null;

        var rawMaximum = Environment.GetEnvironmentVariable(
            "VPN_CHECKPOINT_MAX_CONFIGS_BETWEEN_PUSHES");
        var maximum = string.IsNullOrWhiteSpace(rawMaximum)
            ? 1
            : int.TryParse(rawMaximum, out var parsed)
                ? parsed
                : throw new InvalidOperationException(
                    "VPN_CHECKPOINT_MAX_CONFIGS_BETWEEN_PUSHES must be an integer between 1 and 500.");
        return new GitCheckpointPublisher(
            Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory(),
            branch,
            maximum);
    }

    public async Task QueueCheckpointAsync(
        string checkpointFilePath,
        bool isConfiguration = true,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var relativePath = Path.GetRelativePath(
            _repositoryRoot, Path.GetFullPath(checkpointFilePath));
        if (relativePath == "." ||
            relativePath == ".." ||
            relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            Path.IsPathRooted(relativePath))
            throw new InvalidOperationException("Checkpoint file must be inside the checked-out repository.");

        relativePath = relativePath.Replace(Path.DirectorySeparatorChar, '/');
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _pendingPaths.Add(relativePath);
            if (isConfiguration)
                _pendingConfigurations++;
            if (force || _pendingConfigurations >= _maximumConfigurationsBetweenPushes)
                await FlushCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await FlushCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task FlushCoreAsync(CancellationToken cancellationToken)
    {
        if (_pendingPaths.Count == 0)
            return;

        var paths = _pendingPaths.OrderBy(path => path, StringComparer.Ordinal).ToArray();
        await RunGitAsync(["add", "--force", "--", .. paths], cancellationToken);
        var diff = await RunGitAsync(
            ["diff", "--cached", "--quiet", "--", .. paths],
            cancellationToken,
            allowedExitCodes: [0, 1]);
        if (diff.ExitCode == 1)
        {
            var commitMessage = $"checkpoint: persist {paths.Length} validation result(s)";
            await RunGitAsync(["commit", "--message", commitMessage], cancellationToken);
        }
        await PushWithRetryAsync(cancellationToken);

        _pendingPaths.Clear();
        _pendingConfigurations = 0;
    }

    private async Task PushWithRetryAsync(CancellationToken cancellationToken)
    {
        var remoteRef = $"refs/remotes/origin/{_branch}";
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var push = await RunGitAsync(
                ["push", "origin", $"HEAD:refs/heads/{_branch}"],
                cancellationToken,
                allowFailure: true);
            if (push.ExitCode == 0)
                return;

            Console.WriteLine(
                $"[Checkpoint Git] Push attempt {attempt}/3 failed; checking the remote branch before retry.");

            var fetch = await RunGitAsync(
                ["fetch", "origin", $"+refs/heads/{_branch}:{remoteRef}"],
                cancellationToken,
                allowFailure: true);
            if (fetch.ExitCode == 0)
            {
                var remoteIsAncestor = await RunGitAsync(
                    ["merge-base", "--is-ancestor", remoteRef, "HEAD"],
                    cancellationToken,
                    allowedExitCodes: [0, 1]);
                if (remoteIsAncestor.ExitCode == 1)
                {
                    var rebase = await RunGitAsync(
                        ["rebase", remoteRef],
                        cancellationToken,
                        allowFailure: true);
                    if (rebase.ExitCode != 0)
                    {
                        await RunGitAsync(
                            ["rebase", "--abort"],
                            cancellationToken,
                            allowFailure: true);
                        throw new InvalidOperationException(
                            $"Checkpoint branch '{_branch}' diverged and could not be rebased safely. " +
                            "The local result was retained; no force push was attempted.");
                    }
                }
            }

            if (attempt < 3)
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken);
        }

        throw new IOException(
            $"Could not push validation checkpoints to branch '{_branch}' after three attempts.");
    }

    private async Task<GitResult> RunGitAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        bool allowFailure = false,
        IReadOnlyList<int>? allowedExitCodes = null)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = _repositoryRoot,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        process.StartInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        if (!process.Start())
            throw new InvalidOperationException("Git checkpoint process could not be started.");

        var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var result = new GitResult(
            process.ExitCode,
            await standardOutput,
            await standardError);

        if (result.ExitCode == 0 ||
            allowFailure ||
            allowedExitCodes?.Contains(result.ExitCode) == true)
            return result;

        throw new InvalidOperationException(
            $"Git checkpoint command '{arguments[0]}' failed with exit code {result.ExitCode}.");
    }

    private sealed record GitResult(int ExitCode, string StandardOutput, string StandardError);
}
