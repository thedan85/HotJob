using System.Globalization;
using hotjob.Services.Common;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Candidate;

/// <summary>
/// Saves CVs under <c>{root}/{candidateId}/{guid}.{ext}</c> in a private root
/// outside wwwroot. The stored name is generated and the stored URL is only a
/// file key served by the authorized download endpoint; it is never a
/// static-file URL.
/// </summary>
public sealed class CvFileStorage : ICvFileStorage
{
    /// <summary>Largest CV accepted, in bytes (5 MB).</summary>
    public const long MaxFileSizeBytes = CvFileValidation.MaxFileSizeBytes;

    /// <summary>File-key prefix for every stored CV.</summary>
    public const string PublicPrefix = UploadUrlPolicy.LocalPrefix;

    private const string PendingDeleteFileName = ".pending-delete.txt";
    private const string RecheckPrefix = "recheck:";

    private readonly string fullRoot;
    private readonly string pendingPath;
    private readonly ILogger<CvFileStorage> logger;
    private readonly object pendingGate = new();

    public CvFileStorage(string rootPath, ILogger<CvFileStorage> logger)
    {
        this.logger = logger;
        fullRoot = Path.GetFullPath(rootPath);
        pendingPath = Path.Combine(fullRoot, PendingDeleteFileName);
        DrainPendingDeletes();
    }

    public async Task<ServiceResult<string>> SaveAsync(
        int candidateId,
        string? fileName,
        long length,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        if (candidateId <= 0)
            return ServiceResult<string>.Fail(ServiceErrorType.Validation, "Choose a candidate first.");
        if (content is null)
            return ServiceResult<string>.Fail(ServiceErrorType.Validation, "Choose a file to upload.");
        if (length <= 0)
            return ServiceResult<string>.Fail(ServiceErrorType.Validation, "The selected file is empty.");
        if (length > MaxFileSizeBytes)
            return ServiceResult<string>.Fail(ServiceErrorType.Validation, "CV files must be 5 MB or smaller.");

        var validation = CvFileValidation.ValidateMetadata(fileName, length);
        if (!validation.Success)
            return ServiceResult<string>.Fail(validation.ErrorType!.Value, validation.Errors);

        // Read with the parse path's 10s bounded read: a slow-drip stream fails
        // here and nothing is written, so no partial file is left behind.
        var validated = await CvFileValidation.ReadValidatedAsync(content, fileName, cancellationToken);
        if (!validated.Success)
            return ServiceResult<string>.Fail(validated.ErrorType!.Value, validated.Errors);

        ServiceResult structure;
        using (var structureDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            structureDeadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                structure = await Task.Run(
                    () => CvFileValidation.ValidateStructure(validated.Data!.Bytes, validated.Data.Extension, structureDeadline.Token),
                    CancellationToken.None).WaitAsync(structureDeadline.Token);
            }
            catch (OperationCanceledException)
            {
                return ServiceResult<string>.Fail(ServiceErrorType.Validation,
                    "We could not read the file. Please try again or fill in manually.");
            }
        }
        if (!structure.Success)
            return ServiceResult<string>.Fail(structure.ErrorType!.Value, structure.Errors);

        DrainPendingDeletes();

        var directory = Path.Combine(fullRoot, candidateId.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);

        var safeName = $"{Guid.NewGuid():N}{validated.Data.Extension}";
        var fullPath = Path.Combine(directory, safeName);
        var relativeUrl = $"{PublicPrefix}{candidateId.ToString(CultureInfo.InvariantCulture)}/{safeName}";

        try
        {
            await File.WriteAllBytesAsync(fullPath, validated.Data.Bytes, cancellationToken);
        }
        catch
        {
            if (File.Exists(fullPath))
                File.Delete(fullPath);
            throw;
        }

        return ServiceResult<string>.Ok(relativeUrl);
    }

    public Task<bool> DeleteAsync(string? relativeUrl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DrainPendingDeletes();

        var fullPath = ResolveFullPath(relativeUrl);
        if (fullPath is null)
            return Task.FromResult(true);

        if (TryDeleteFile(fullPath))
            return Task.FromResult(true);

        RecordPendingDelete(relativeUrl!);
        logger.LogWarning("Could not delete a stored CV file; it was recorded for retry.");
        return Task.FromResult(false);
    }

    public bool TryResolvePath(string? relativeUrl, out string fullPath)
    {
        var resolved = ResolveFullPath(relativeUrl);
        fullPath = resolved ?? string.Empty;
        return resolved is not null;
    }

    private string? ResolveFullPath(string? relativeUrl)
    {
        if (string.IsNullOrWhiteSpace(relativeUrl)
            || !relativeUrl.StartsWith(PublicPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var relative = relativeUrl[PublicPrefix.Length..];
        if (relative.Contains("..", StringComparison.Ordinal))
            return null;

        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relative));
        var rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(rootWithSeparator, StringComparison.Ordinal) ? fullPath : null;
    }

    private bool TryDeleteFile(string fullPath)
    {
        if (!File.Exists(fullPath))
            return true;

        try
        {
            File.Delete(fullPath);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void RecordPendingDelete(string relativeUrl)
    {
        lock (pendingGate)
        {
            try
            {
                Directory.CreateDirectory(fullRoot);
                File.AppendAllText(pendingPath, relativeUrl + Environment.NewLine);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Could not record a pending CV delete for retry.");
            }
        }
    }

    public Task RecordPendingDeleteAsync(string? relativeUrl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(relativeUrl))
            return Task.CompletedTask;

        lock (pendingGate)
        {
            try
            {
                Directory.CreateDirectory(fullRoot);
                File.AppendAllText(pendingPath, RecheckPrefix + relativeUrl + Environment.NewLine);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not record a pending CV recheck.");
            }
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ReadPendingRecheckUrlsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (pendingGate)
        {
            if (!File.Exists(pendingPath))
                return Task.FromResult<IReadOnlyList<string>>([]);
            try
            {
                var urls = File.ReadAllLines(pendingPath)
                    .Select(line => line.Trim())
                    .Where(line => line.StartsWith(RecheckPrefix, StringComparison.Ordinal))
                    .Select(line => line[RecheckPrefix.Length..])
                    .Where(url => url.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                return Task.FromResult<IReadOnlyList<string>>(urls);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not read pending CV rechecks.");
                return Task.FromResult<IReadOnlyList<string>>([]);
            }
        }
    }

    public Task CompletePendingRecheckAsync(string? relativeUrl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(relativeUrl))
            return Task.CompletedTask;

        lock (pendingGate)
        {
            if (!File.Exists(pendingPath))
                return Task.CompletedTask;
            try
            {
                var remaining = File.ReadAllLines(pendingPath)
                    .Where(line =>
                    {
                        var trimmed = line.Trim();
                        return !string.Equals(trimmed, relativeUrl, StringComparison.Ordinal)
                            && !string.Equals(trimmed, RecheckPrefix + relativeUrl, StringComparison.Ordinal);
                    })
                    .ToList();
                if (remaining.Count == 0)
                    File.Delete(pendingPath);
                else
                    File.WriteAllLines(pendingPath, remaining);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not complete a pending CV recheck record.");
            }
        }
        return Task.CompletedTask;
    }
    private void DrainPendingDeletes()
    {
        lock (pendingGate)
        {
            if (!File.Exists(pendingPath))
                return;

            string[] lines;
            try
            {
                lines = File.ReadAllLines(pendingPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return;
            }

            var remaining = new List<string>();
            foreach (var line in lines.Select(url => url.Trim()).Distinct(StringComparer.Ordinal))
            {
                if (line.Length == 0)
                    continue;
                if (line.StartsWith(RecheckPrefix, StringComparison.Ordinal))
                {
                    // Reference status unknown: only the caller can recheck safely.
                    remaining.Add(line);
                    continue;
                }
                var fullPath = ResolveFullPath(line);
                if (fullPath is null || TryDeleteFile(fullPath))
                    continue;
                remaining.Add(line);
            }

            try
            {
                if (remaining.Count == 0)
                    File.Delete(pendingPath);
                else
                    File.WriteAllLines(pendingPath, remaining);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not rewrite the pending CV delete log.");
            }
        }
    }
}
