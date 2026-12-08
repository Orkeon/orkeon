using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orkeon.Domain.FileSystem;
using Orkeon.Domain.Tools.Security;
using Orkeon.Infrastructure.Configuration;

namespace Orkeon.Infrastructure.Security;

/// <summary>
/// Validates file system paths against security rules to prevent directory traversal,
/// access to sensitive system files, and execution of dangerous file types.
/// </summary>
public partial class PathValidator : IPathValidator
{
    private readonly PathSecurityOptions _options;
    private readonly ILogger _logger;

    // Set while ValidateForListing runs on this thread: validation is synchronous, so the flag never crosses an await.
    [ThreadStatic]
    private static bool t_listing;

    /// <summary>
    /// Built-in blocked file extensions (dangerous executables and scripts).
    /// </summary>
    private static readonly HashSet<string> BuiltInBlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".bat", ".cmd", ".ps1", ".sh", ".bash",
        ".vbs", ".wsf", ".msi", ".com", ".scr", ".pif"
    };

    /// <summary>
    /// The built-in blocked extensions that hold script text: a plain read of one is allowed
    /// (reading is not executing) unless <see cref="PathSecurityOptions.BlockReadsOfBlockedExtensions"/>
    /// is set. Binaries stay refused for every operation.
    /// </summary>
    private static readonly HashSet<string> ReadableScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".ps1", ".sh", ".bash", ".vbs", ".wsf"
    };

    /// <summary>
    /// Blocked system paths that should never be accessible.
    /// </summary>
    private static readonly string[] BlockedSystemPaths =
    [
        "/etc/passwd",
        "/etc/shadow",
        "/etc/hosts",
        "/root/.ssh"
    ];

    /// <summary>Initializes a new instance of <see cref="PathValidator"/>.</summary>
    /// <param name="options">The path security options.</param>
    /// <param name="logger">The logger.</param>
    public PathValidator(IOptions<PathSecurityOptions> options, ILogger<PathValidator> logger)
    {
        _options = options?.Value ?? new PathSecurityOptions();
        ArgumentNullException.ThrowIfNull(logger);
        _logger = new ListingAwareLogger(logger);
    }

    /// <summary>
    /// Constructor for testing without DI.
    /// </summary>
    public PathValidator(PathSecurityOptions options, ILogger<PathValidator> logger)
    {
        _options = options ?? new PathSecurityOptions();
        ArgumentNullException.ThrowIfNull(logger);
        _logger = new ListingAwareLogger(logger);
    }

    /// <summary>
    /// <see cref="ValidatePath(string, FileAccessRights, string?)"/> for an entry a listing is about to show: the
    /// answer is the same, but a denial is no attempt of anyone's - the entry is only left out - so it is logged at
    /// Debug, never as a warning per file of a build folder.
    /// </summary>
    internal PathValidationResult ValidateForListing(string requestedPath, FileAccessRights requiredRight)
    {
        var before = t_listing;
        t_listing = true;
        try
        {
            return ValidatePath(requestedPath, requiredRight);
        }
        finally
        {
            t_listing = before;
        }
    }

    /// <summary>Passes every entry on, a warning written during <see cref="ValidateForListing"/> as Debug.</summary>
    private sealed class ListingAwareLogger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(Demote(logLevel));

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var level = Demote(logLevel);
            if (inner.IsEnabled(level))
                inner.Log(level, eventId, state, exception, formatter);
        }

        private static LogLevel Demote(LogLevel logLevel) =>
            t_listing && logLevel == LogLevel.Warning ? LogLevel.Debug : logLevel;
    }

    /// <inheritdoc />
    public PathValidationResult ValidatePath(string requestedPath, string? workspaceRoot = null)
        => Validate(requestedPath, workspaceRoot, isPlainRead: false);

    /// <inheritdoc />
    public PathValidationResult ValidatePath(string requestedPath, FileAccessRights requiredRight, string? workspaceRoot = null)
        => Validate(requestedPath, workspaceRoot, isPlainRead: requiredRight == FileAccessRights.Read);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Fail-closed path validation: any failure normalizing the requested path or workspace root via Path.GetFullPath is logged and converted into a Denied result rather than throwing.")]
    private PathValidationResult Validate(string requestedPath, string? workspaceRoot, bool isPlainRead)
    {
        // Null/empty check
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            LogPathValidationDeniedNullOr();
            return PathValidationResult.Denied("Path cannot be null or empty");
        }

        // Very long path check
        if (requestedPath.Length > 4096)
        {
            LogPathValidationDeniedPathExceeds(requestedPath.Length);
            return PathValidationResult.Denied("Path exceeds maximum allowed length of 4096 characters");
        }

        string resolvedPath;
        try
        {
            resolvedPath = Path.GetFullPath(requestedPath);
        }
        catch (Exception ex)
        {
            LogPathValidationDeniedFailedTo(ex, requestedPath);
            return PathValidationResult.Denied($"Invalid path: {ex.Message}");
        }

        // Check blocked system paths
        var systemPathCheck = CheckBlockedSystemPaths(resolvedPath);
        if (!systemPathCheck.IsAllowed)
            return systemPathCheck;

        // Check blocked extensions
        var extensionCheck = CheckBlockedExtensions(resolvedPath, isPlainRead);
        if (!extensionCheck.IsAllowed)
            return extensionCheck;

        // Resolve workspace root
        var effectiveWorkspaceRoot = workspaceRoot
            ?? _options.DefaultWorkspaceRoot
            ?? Directory.GetCurrentDirectory();

        string resolvedWorkspaceRoot;
        try
        {
            resolvedWorkspaceRoot = Path.GetFullPath(effectiveWorkspaceRoot);
        }
        catch (Exception ex)
        {
            LogPathValidationDeniedFailedTo2(ex, effectiveWorkspaceRoot);
            return PathValidationResult.Denied($"Invalid workspace root: {ex.Message}");
        }

        // Symlink resolution
        if (_options.ResolveSymlinks)
        {
            var symlinkCheck = ResolveAndCheckSymlink(ref resolvedPath, resolvedWorkspaceRoot);
            if (symlinkCheck != null && !symlinkCheck.IsAllowed)
                return symlinkCheck;
        }

        // Check if path is within workspace root or additional allowed directories
        if (!IsPathUnderAllowedDirectory(resolvedPath, resolvedWorkspaceRoot))
        {
            LogPathValidationDeniedIsOutside(resolvedPath, resolvedWorkspaceRoot);
            return PathValidationResult.Denied($"Path is outside the allowed workspace directory");
        }

        LogPathValidationAllowed(resolvedPath);
        return PathValidationResult.Allowed(resolvedPath);
    }

    private PathValidationResult CheckBlockedSystemPaths(string resolvedPath)
    {
        var normalizedPath = resolvedPath.Replace('\\', '/');
        foreach (var blockedPath in BlockedSystemPaths)
        {
            if (normalizedPath.Equals(blockedPath, StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.StartsWith(blockedPath + "/", StringComparison.OrdinalIgnoreCase))
            {
                LogPathValidationDeniedMatchesBlocked(resolvedPath, blockedPath);
                return PathValidationResult.Denied($"Access to system path '{blockedPath}' is not allowed");
            }
        }
        return PathValidationResult.Allowed(resolvedPath);
    }

    private PathValidationResult CheckBlockedExtensions(string resolvedPath, bool isPlainRead)
    {
        // Windows drops trailing dots and spaces from a file name, and a shell runs 'run.sh ' as
        // readily as 'run.sh': strip them first, or "run.sh." has no extension and "run.sh " has ".sh ".
        var extension = Path.GetExtension(resolvedPath.TrimEnd(' ', '.'));
        if (string.IsNullOrEmpty(extension))
            return PathValidationResult.Allowed(resolvedPath);

        var readExempt = isPlainRead
                         && !_options.BlockReadsOfBlockedExtensions
                         && ReadableScriptExtensions.Contains(extension);
        if (BuiltInBlockedExtensions.Contains(extension) && !readExempt)
        {
            LogPathValidationDeniedHasBlocked(resolvedPath, extension);
            return PathValidationResult.Denied($"File extension '{extension}' is not allowed");
        }

        if (_options.AdditionalBlockedExtensions.Contains(extension))
        {
            LogPathValidationDeniedHasAdditional(resolvedPath, extension);
            return PathValidationResult.Denied($"File extension '{extension}' is not allowed");
        }

        return PathValidationResult.Allowed(resolvedPath);
    }

    // NOTE (P4-VFS-40): VirtualFileEntry.LinkTarget (from P1-VFS-03, via IFileSystemService.TryGetEntryAsync)
    // already exposes symlink information as a virtual path. Callers that go through IFileSystemService
    // should use TryGetEntryAsync + entry.LinkTarget instead of this low-level sync check.
    // This method is kept synchronous because ValidatePath is called on hot paths where an async cascade
    // would require invasive changes across the tool layer (pragmatic trade-off).
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Symlink-resolution barrier: any I/O failure probing symlink targets (e.g. the file does not exist yet for a write) is logged and treated as 'no symlink redirection to check' — the path itself was already validated above.")]
    private PathValidationResult? ResolveAndCheckSymlink(ref string resolvedPath, string resolvedWorkspaceRoot)
    {
        try
        {
            var fileInfo = new FileInfo(resolvedPath);
            if (fileInfo.LinkTarget != null)
            {
                // Resolve the symlink target
                var symlinkTarget = Path.GetFullPath(fileInfo.LinkTarget,
                    Path.GetDirectoryName(resolvedPath) ?? resolvedPath);

                if (!IsPathUnderAllowedDirectory(symlinkTarget, resolvedWorkspaceRoot))
                {
                    LogPathValidationDeniedSymlinkPoints(resolvedPath, symlinkTarget);
                    return PathValidationResult.Denied("Symlink target is outside the allowed workspace directory");
                }

                resolvedPath = symlinkTarget;
            }

            // Also check directory symlinks in the path
            var dirInfo = new DirectoryInfo(Path.GetDirectoryName(resolvedPath) ?? resolvedPath);
            if (dirInfo.LinkTarget != null)
            {
                var dirTarget = Path.GetFullPath(dirInfo.LinkTarget,
                    dirInfo.Parent?.FullName ?? resolvedPath);

                var targetFilePath = Path.Combine(dirTarget, Path.GetFileName(resolvedPath));
                if (!IsPathUnderAllowedDirectory(targetFilePath, resolvedWorkspaceRoot))
                {
                    LogPathValidationDeniedDirectorySymlink();
                    return PathValidationResult.Denied("Directory symlink target is outside the allowed workspace directory");
                }

                resolvedPath = targetFilePath;
            }
        }
        catch (Exception ex)
        {
            LogCouldNotCheckSymlinksFor(ex, resolvedPath);
            // If the file doesn't exist yet (e.g., for write operations), we can't check symlinks
            // but the path itself has already been validated
        }

        return null;
    }

    private bool IsPathUnderAllowedDirectory(string resolvedPath, string resolvedWorkspaceRoot)
    {
        // CRITICAL: containment is decided on a directory separator, never on a bare string
        // prefix, so a sibling folder whose name merely starts with the workspace name stays
        // outside. That rule belongs to PhysicalPathContainment for the whole framework, and
        // the guard behind the runners' external-mounts option asks it the very same question.
        if (PhysicalPathContainment.IsUnder(resolvedPath, resolvedWorkspaceRoot))
            return true;

        // Check additional allowed directories
        foreach (var allowedDir in _options.AdditionalAllowedDirectories)
        {
            try
            {
                var resolvedAllowedDir = Path.GetFullPath(allowedDir);
                if (PhysicalPathContainment.IsUnder(resolvedPath, resolvedAllowedDir))
                    return true;
            }
            catch (Exception ex) when (ex is ArgumentException or System.Security.SecurityException or PathTooLongException or NotSupportedException)
            {
                // Skip invalid additional directories
            }
        }

        return false;
    }


    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Path validation denied: null or empty path")]
    private partial void LogPathValidationDeniedNullOr();

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Path validation denied: path exceeds maximum length ({Length})")]
    private partial void LogPathValidationDeniedPathExceeds(int length);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Path validation denied: failed to resolve path '{Path}'")]
    private partial void LogPathValidationDeniedFailedTo(Exception ex, object path);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "Path validation denied: failed to resolve workspace root '{Root}'")]
    private partial void LogPathValidationDeniedFailedTo2(Exception ex, object root);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Path validation denied: '{Path}' is outside workspace root '{Root}'")]
    private partial void LogPathValidationDeniedIsOutside(object path, object root);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Debug, Message = "Path validation allowed: '{Path}'")]
    private partial void LogPathValidationAllowed(object path);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Path validation denied: '{Path}' matches blocked system path '{Blocked}'")]
    private partial void LogPathValidationDeniedMatchesBlocked(object path, object blocked);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Path validation denied: '{Path}' has blocked extension '{Extension}'")]
    private partial void LogPathValidationDeniedHasBlocked(object path, object extension);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Path validation denied: '{Path}' has additional blocked extension '{Extension}'")]
    private partial void LogPathValidationDeniedHasAdditional(object path, object extension);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Path validation denied: symlink '{Path}' points outside workspace to '{Target}'")]
    private partial void LogPathValidationDeniedSymlinkPoints(object path, object target);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Path validation denied: directory symlink points outside workspace")]
    private partial void LogPathValidationDeniedDirectorySymlink();

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Debug, Message = "Could not check symlinks for '{Path}' (file may not exist yet)")]
    private partial void LogCouldNotCheckSymlinksFor(Exception ex, object path);

}
