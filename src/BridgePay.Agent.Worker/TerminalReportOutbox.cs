using System.Text.Json;
using BridgePay.Agent.Contracts;

namespace BridgePay.Agent.Worker;

public sealed class TerminalReportOutbox(string directory)
{
    public async Task SaveAsync(TerminalReport report)
    {
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, $"{report.ReportId:N}.json");
        var temporary = destination + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, report);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public IEnumerable<string> PendingFiles() =>
        Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.json") : [];

    public async Task<TerminalReport> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<TerminalReport>(stream, cancellationToken: cancellationToken)
            ?? throw new JsonException("The pending report is empty.");
    }

    public void Complete(string path) => File.Delete(path);

    public void CheckWritable()
    {
        Directory.CreateDirectory(directory);
        var probe = Path.Combine(directory, ".write-test");
        using var stream = new FileStream(probe, FileMode.Create, FileAccess.Write, FileShare.None,
            bufferSize: 4096, FileOptions.DeleteOnClose);
    }
}
