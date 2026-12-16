namespace Momos.Worker.Execution;

/// <summary>Writes a file into a session, for a sandbox that cannot fetch it itself.</summary>
public interface ISessionFileUpload
{
    Task UploadAsync(ExecutionSessionHandle session, string path, Stream content, CancellationToken cancellationToken = default);
}
