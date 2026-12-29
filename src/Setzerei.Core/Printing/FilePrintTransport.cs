// SPDX-License-Identifier: MIT
using Setzerei.Core.Printers;

namespace Setzerei.Core.Printing;

/// <summary>Schreibt Druckdaten in den Datenordner. Nur für Demo und Tests: Auf einem Server druckt niemand in Dateien.</summary>
internal sealed class FilePrintTransport(DataFolder folder, PrintingOptions options) : IPrintTransport
{
    public const string FolderName = "druckdateien";

    public PrinterConnection Connection => PrinterConnection.File;

    public Task<IPrintLink> OpenAsync(PrinterTarget printer, TransportJob job, CancellationToken ct)
    {
        if (!options.AllowFiles) throw new TransportException(PrintingErrors.ConnectionUnsupported.Info(("connection", "file")), started: false);
        // Nur ein schlichter Name, nie ein Pfad: Die Adresse stammt aus der Druckerverwaltung.
        var name = printer.Address.Trim();
        if (name.Length is 0 or > 100 || name.StartsWith('.') || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' '))
        {
            throw new TransportException(PrintingErrors.AddressInvalid.Info(("address", printer.Address)), started: false);
        }
        return Task.FromResult<IPrintLink>(new Link(Path.Combine(folder.Path(FolderName), name), job.Id));
    }

    private sealed class Link(string target, string id) : IPrintLink
    {
        public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken abort)
        {
            try
            {
                Directory.CreateDirectory(target);
                await File.WriteAllBytesAsync(Path.Combine(target, id + ".prn"), data.ToArray(), abort);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new TransportException(PrintingErrors.ConnectionFailed.Info(("address", Path.GetFileName(target)), ("reason", ex.GetType().Name)), started: false, ex);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
