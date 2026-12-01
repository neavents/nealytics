namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Storage.Wal;

internal sealed class FilesystemOutboundTransport : IOutboundSinkTransport
{
    public Task<OutboundTransportOutcome> PublishAsync(
        OutboundSink sink,
        Guid exportId,
        string tenantId,
        OutboundExportArtifact artifact,
        Action onBeforeCommit,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string baseDirectory = Path.Combine(Path.GetFullPath(sink.DirectoryPath), sink.ProjectId);
        string exportFolder = Path.Combine(baseDirectory, exportId.ToString("N"));
        List<string> missing = WalDirectory.FindMissingDirectories(exportFolder, Directory.Exists);
        Directory.CreateDirectory(exportFolder);

        string partFile = Path.Combine(exportFolder, "part-00000." + artifact.FileExtension);
        string manifestFile = Path.Combine(exportFolder, "_SUCCESS.json");

        WriteAtomicDurableFile(exportFolder, partFile, artifact.PartData, artifact.PartSha256);

        onBeforeCommit();

        string manifestSha = Convert.ToHexStringLower(SHA256.HashData(artifact.SuccessManifestBytes));
        WriteAtomicDurableFile(exportFolder, manifestFile, artifact.SuccessManifestBytes, manifestSha);

        foreach (string created in missing)
        {
            string? parent = Path.GetDirectoryName(created);
            if (parent is not null)
            {
                WalDirectoryDurability.Synchronize(parent);
            }
        }
        WalDirectoryDurability.Synchronize(exportFolder);
        return Task.FromResult(OutboundTransportOutcome.Complete());
    }

    private static void WriteAtomicDurableFile(string folder, string finalPath, byte[] data, string expectedSha256Lower)
    {
        if (File.Exists(finalPath))
        {
            string existingSha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(finalPath)));
            if (string.Equals(existingSha, expectedSha256Lower, StringComparison.Ordinal))
            {
                return;
            }
            throw new OutboundExportException(409, "destination_conflict");
        }
        string tempPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream fs = new(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true);
                RandomAccess.FlushToDisk(fs.SafeFileHandle);
            }
            File.Move(tempPath, finalPath, overwrite: false);
            WalDirectoryDurability.Synchronize(folder);
        }
        catch (IOException) when (File.Exists(finalPath))
        {
            string existingSha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(finalPath)));
            if (!string.Equals(existingSha, expectedSha256Lower, StringComparison.Ordinal))
            {
                throw new OutboundExportException(409, "destination_conflict");
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }
}
