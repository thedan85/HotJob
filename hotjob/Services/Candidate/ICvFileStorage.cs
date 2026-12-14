using hotjob.Services.Common;

namespace hotjob.Services.Candidate;

/// <summary>Stores candidate CV files below a single private root and returns their file key URL.</summary>
public interface ICvFileStorage
{
    /// <summary>Validates and stores one CV file for the candidate.</summary>
    /// <param name="candidateId">Owner of the file; also the sub-directory name.</param>
    /// <param name="fileName">Original browser file name, used only for validation and extension.</param>
    /// <param name="length">Reported file length in bytes.</param>
    /// <param name="content">File content stream.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The relative URL to store on <c>Resume.FileUrl</c>, or a validation error.</returns>
    Task<ServiceResult<string>> SaveAsync(
        int candidateId,
        string? fileName,
        long length,
        Stream content,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes a previously stored CV file. Unknown or foreign URLs are ignored.</summary>
    /// <param name="relativeUrl">Value previously returned by <see cref="SaveAsync"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the file is gone (or there was nothing to delete); false when deletion failed and the URL was recorded for retry.</returns>
    Task<bool> DeleteAsync(string? relativeUrl, CancellationToken cancellationToken = default);

    /// <summary>Resolves a stored file key to a local path inside the storage root.</summary>
    /// <param name="relativeUrl">Value previously returned by <see cref="SaveAsync"/>.</param>
    /// <param name="fullPath">Local path when the URL is valid.</param>
    /// <returns>True when the URL resolves inside the storage root.</returns>
    bool TryResolvePath(string? relativeUrl, out string fullPath);

    /// <summary>Records a file whose reference check failed before deletion, for a later rechecked retry. Default: no record.</summary>
    Task RecordPendingDeleteAsync(string? relativeUrl, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>URLs recorded for rechecked retry. Default: none.</summary>
    Task<IReadOnlyList<string>> ReadPendingRecheckUrlsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    /// <summary>Removes one rechecked-retry record after it completes. Default: no-op.</summary>
    Task CompletePendingRecheckAsync(string? relativeUrl, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
