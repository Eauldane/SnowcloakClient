using Snowcloak.CacheFile;
using Blake3;

namespace Snowcloak.Infrastructure.Transfers;

public static class ClientScfIngestion
{
    public static async Task<ScfValidationResult> ValidateAndExtractAsync(Stream input, string destinationPath,
        string expectedHash, long? representationLength, CancellationToken cancellationToken)
    {
        var finalPath = Path.GetFullPath(destinationPath);
        var stagedPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".download.tmp";
        try
        {
            var result = await ScfFile.ValidateAndExtractToPathAsync(input, stagedPath,
                new ScfValidationRequest(new ScfExpectedRawHash(expectedHash), ScfReadLimits.Default)
                {
                    ExpectedRepresentationLength = representationLength
                }, cancellationToken).ConfigureAwait(false);
            if (await MatchesExistingAsync(finalPath, result, cancellationToken).ConfigureAwait(false)) return result;
            cancellationToken.ThrowIfCancellationRequested();
            try { File.Move(stagedPath, finalPath, overwrite: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!await MatchesExistingAsync(finalPath, result, cancellationToken).ConfigureAwait(false)) throw;
            }
            return result;
        }
        finally
        {
            try { File.Delete(stagedPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<bool> MatchesExistingAsync(string path, ScfValidationResult result, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != result.RawBytesWritten) return false;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hasher = Hasher.New();
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                hasher.Update(buffer.AsSpan(0, read));
            return string.Equals(hasher.Finalize().ToString(), result.ComputedRawHash.Hex, StringComparison.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
