// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MailKit;
using Microsoft.Extensions.Logging;
using Plakette.Core.Data;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Automation;

/// <summary>Was eine Quelle vom Server braucht.</summary>
internal sealed class SourceHost(RunStore runs, ActiveStore active, ISettings settings, ISecretProtector secrets, Answers answers, Clock clock, EngineTimes times, ILogger<SourceHost> log, IDataConnections? connections = null)
{
    public EngineTimes Times => times;
    public RunStore Runs => runs;
    public ActiveStore Active => active;
    public ISettings Settings => settings;
    public ISecretProtector Secrets => secrets;
    public Answers Answers => answers;
    public Clock Clock => clock;
    public ILogger Log => log;
    public IDataConnections? Connections => connections;
}

/// <summary>
/// Holt Eingaben einer Automatik ab, bis er angehalten wird. Läuft nur auf dem Knoten, der das Alleinrecht an der Automatik hält. Wirft, wenn die
/// Quelle nicht erreichbar ist; der Aufrufer vermerkt das und beginnt nach einer Pause von vorn.
/// </summary>
internal abstract class SourceReader(SourceHost host, ActiveAutomation automation)
{
    /// <summary>So viele Eingaben dürfen warten, bevor eine Quelle, die es sich leisten kann, langsamer abgibt.</summary>
    private const int Ahead = 500;

    protected SourceHost Host => host;
    protected ActiveAutomation Automation => automation;

    /// <summary>Erreichbar gewesen; der Aufrufer löscht damit einen Vermerk.</summary>
    public Func<Task> Reached { get; set; } = () => Task.CompletedTask;

    /// <summary>Die Quelle arbeitet, aber etwas verlangt nach einem Menschen; der Aufrufer vermerkt es, ohne sie anzuhalten.</summary>
    public Func<ApiException, Task> Trouble { get; set; } = _ => Task.CompletedTask;

    public abstract Task RunAsync(CancellationToken ct);

    /// <summary>Passende Quelle.</summary>
    public static SourceReader? For(SourceHost host, ActiveAutomation automation) => automation.Definition.Source.Kind switch
    {
        SourceKind.Folder => new FolderReader(host, automation),
        SourceKind.Tcp => new TcpReader(host, automation),
        SourceKind.Database => new DatabaseReader(host, automation),
        SourceKind.Schedule => new ScheduleReader(host, automation),
        SourceKind.Mail => new MailReader(host, automation),
        _ => null, // HTTP kommt über die Schnittstelle, auf jedem Knoten
    };

    protected Task<IReadOnlyList<Accepted>> AddAsync(IReadOnlyList<Delivery> deliveries, Func<DbTx, Task>? also, CancellationToken ct) => host.Runs.AddAsync(automation.Id, automation.Repeats, deliveries, also, ct);

    /// <summary>Wartet, bis die Verarbeitung nachkommt; was noch nicht abgeholt ist, liegt bei der Quelle am sichersten.</summary>
    protected async Task RoomAsync(CancellationToken ct)
    {
        while (await host.Runs.OpenAsync(automation.Id, ct) > Ahead) await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
    }

    protected async Task<long> MaxBytesAsync(CancellationToken ct) => (await host.Settings.GetAsync<AutomationRunSettings>(ct)).MaxInputMegabytes * 1024L * 1024;

    protected static ApiException TooLarge(long bytes, long max) => AutomationErrors.InputTooLarge.With(("megabytes", (bytes / 1048576.0).ToString("0.#", CultureInfo.InvariantCulture)), ("max", max / 1048576));
}

/// <summary>
/// Ordner auf dem Server oder einer Freigabe. Eine Datei wird erst genommen, wenn sie sich nicht mehr ändert und niemand sie offen hat. Dann wandert
/// sie mit einem Umbenennen in einen Arbeitsordner; damit gehört sie genau dieser Automatik, auch wenn der Server gleich darauf ausfällt.
/// </summary>
internal sealed class FolderReader(SourceHost host, ActiveAutomation automation) : SourceReader(host, automation)
{
    private const int MaxFiles = 50;
    private const long MaxBatchBytes = 32 * 1024 * 1024;

    private readonly FolderSource _source = automation.Definition.Source.Folder ?? new FolderSource();
    private readonly Dictionary<string, (long Size, DateTime Changed, long Since)> _seen = new(StringComparer.Ordinal);

    /// <summary>Dateien, die sich nicht nehmen oder lesen ließen: Name, letzter Grund und wann es der nächste Versuch wert ist.</summary>
    private readonly Dictionary<string, Skipped> _skipped = new(StringComparer.Ordinal);

    private sealed record Skipped(string Name, object Detail, int Attempts, long Next);

    public override async Task RunAsync(CancellationToken ct)
    {
        try
        {
            var recover = true;
            while (true)
            {
                await RoomAsync(ct);
                // Jedes Mal prüfen: Rechte und Verknüpfungen können sich ändern, während die Automatik läuft.
                var (folder, work) = Prepare(await Host.Settings.GetAsync<AutomationAccessSettings>(ct), _source, Automation.Id);
                if (recover) await RecoverAsync(folder, work, ct);
                var (taken, pending) = await PassAsync(folder, work, ct);
                await (_skipped.Count == 0 ? Reached() : Trouble(FilesSkipped()));
                recover = _skipped.Any(s => s.Key == WorkKey(s.Value.Name) && s.Value.Next <= Environment.TickCount64);
                if (taken >= MaxFiles) continue;
                await Task.Delay(pending ? TimeSpan.FromSeconds(Math.Min(1, _source.PollSeconds)) : TimeSpan.FromSeconds(_source.PollSeconds), ct);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw AutomationErrors.FolderUnavailable.With(("path", Path.Join(_source.Root, _source.Path)), ("detail", InputFiles.Reason(ex)));
        }
    }

    /// <summary>Prüft den Ordner und legt den Arbeitsordner an; damit ist auch klar, dass der Server hier schreiben darf.</summary>
    private static (string Folder, string Work) Prepare(AutomationAccessSettings access, FolderSource source, string automationId)
    {
        var (folder, work) = InputFiles.Locate(access, source, automationId);
        Directory.CreateDirectory(work);
        return (folder, work);
    }

    /// <summary>Dateien, die umbenannt, aber noch nicht angenommen waren, als der Server ausfiel oder als sie sich nicht lesen ließen.</summary>
    private async Task RecoverAsync(string folder, string work, CancellationToken ct)
    {
        var (known, _) = await Host.Runs.OpenDeliveriesAsync(Automation.Id, ct); // vor dem Lesen, siehe dort
        var files = Directory.EnumerateFiles(work).Order(StringComparer.Ordinal).ToList();
        foreach (var gone in _skipped.Keys.Where(k => k.StartsWith(WorkKey(""), StringComparison.Ordinal)).Except(files.Select(f => WorkKey(Path.GetFileName(f)))).ToList()) _skipped.Remove(gone);
        foreach (var file in files.Where(f => !IsSkipped(WorkKey(Path.GetFileName(f))) && !known.Contains(KeyOf(f))))
        {
            if (await TryReadAsync(folder, file, ct) is { } delivery) await AddAsync([delivery], null, ct);
        }
    }

    /// <summary>Liest eine Datei des Arbeitsordners; geht das nicht, bleibt sie dort und kommt später wieder dran.</summary>
    private async Task<Delivery?> TryReadAsync(string folder, string workFile, CancellationToken ct)
    {
        var key = WorkKey(Path.GetFileName(workFile));
        try
        {
            var delivery = await ReadAsync(workFile, ct);
            _skipped.Remove(key);
            return delivery;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Skip(folder, key, Path.GetFileName(workFile), ex);
            return null;
        }
    }

    // ---- Übersprungenes ----

    private static string WorkKey(string name) => InputFiles.WorkFolder + "/" + name;

    private bool IsSkipped(string key) => _skipped.TryGetValue(key, out var skipped) && skipped.Next > Environment.TickCount64;

    /// <summary>
    /// Merkt eine Datei vor, statt den ganzen Ordner anzuhalten. Fehlt der Ordner selbst, liegt es nicht an der Datei, und die Störung gilt dem Ordner.
    /// </summary>
    private void Skip(string folder, string key, string name, Exception? cause, object? reason = null)
    {
        if (cause is not null && !Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
        var attempts = _skipped.GetValueOrDefault(key)?.Attempts + 1 ?? 1;
        var detail = reason ?? InputFiles.Reason(cause!);
        if (attempts == 1) Host.Log.LogWarning("Automatik {Automation}: Datei {File} übersprungen: {Message}", Automation.Name, name, cause?.Message ?? detail);
        _skipped[key] = new Skipped(name, detail, attempts, Environment.TickCount64 + 1000L * Math.Min(300, _source.PollSeconds * (1 << Math.Min(attempts - 1, 10))));
    }

    private ApiException FilesSkipped() => _skipped.OrderBy(s => s.Key, StringComparer.Ordinal).First() is var first
        ? AutomationErrors.FilesSkipped.With(("count", _skipped.Count), ("name", first.Key == WorkKey(first.Value.Name) ? InputFiles.OriginalName(first.Value.Name) : first.Value.Name), ("detail", first.Value.Detail)) : throw new UnreachableException();

    private static string KeyOf(string workFile) => "file:" + Path.GetFileName(workFile);

    private async Task<(int Taken, bool Pending)> PassAsync(string folder, string work, CancellationToken ct)
    {
        var found = new DirectoryInfo(folder).EnumerateFiles().Where(f => !f.Name.StartsWith('.') && ServerFolders.Matches(_source.Pattern, f.Name) && f.LinkTarget is null).ToList();
        foreach (var gone in _seen.Keys.Except(found.Select(f => f.Name)).ToList()) _seen.Remove(gone);
        foreach (var gone in _skipped.Keys.Where(k => !k.StartsWith(WorkKey(""), StringComparison.Ordinal)).Except(found.Select(f => f.Name)).ToList()) _skipped.Remove(gone);
        var ready = new List<FileInfo>();
        var pending = false;
        var now = Stopwatch.GetTimestamp();
        foreach (var file in _source.Order == FileOrder.Name ? found.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase) : found.OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            // Was sich vorhin nicht nehmen ließ, hält die übrigen nicht auf.
            if (IsSkipped(file.Name)) continue;
            var (size, changed) = (file.Length, file.LastWriteTimeUtc);
            if (!_seen.TryGetValue(file.Name, out var seen) || seen.Size != size || seen.Changed != changed) _seen[file.Name] = seen = (size, changed, now);
            if (Stopwatch.GetElapsedTime(seen.Since, now) < TimeSpan.FromSeconds(_source.SettleSeconds)) pending = true;
            else
            {
                try
                {
                    if (IsFree(file.FullName)) ready.Add(file);
                    else pending = true;
                }
                catch (Exception ex) when (ex is FileNotFoundException)
                {
                    continue; // jemand anders hat sie weggenommen
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    Skip(folder, file.Name, file.Name, ex);
                    continue;
                }
            }
            // Eine ältere, noch wachsende Datei hält die Reihenfolge auf.
            if (pending || ready.Count >= MaxFiles) break;
        }
        // Was nach dem Anhalten kommt, bleibt im Ordner liegen, wo es jeder sieht.
        if (ready.Count > 0 && !await Host.Active.IsCurrentAsync(Automation, ct)) return (0, true);
        var batch = new List<Delivery>();
        long bytes = 0;
        foreach (var file in ready)
        {
            var target = Path.Combine(work, InputFiles.WorkName(file.Name));
            try
            {
                File.Move(file.FullName, target);
            }
            catch (FileNotFoundException)
            {
                continue; // jemand anders hat sie weggenommen
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                Skip(folder, file.Name, file.Name, ex);
                continue;
            }
            _seen.Remove(file.Name);
            _skipped.Remove(file.Name);
            if (await TryReadAsync(folder, target, ct) is not { } delivery) continue;
            // Der Arbeitsname kann gekürzt sein; die Ausführung kennt den ganzen.
            batch.Add(delivery with { Name = file.Name });
            bytes += delivery.Bytes.Length;
            if (bytes < MaxBatchBytes) continue;
            await AddAsync(batch, null, ct);
            batch.Clear();
            bytes = 0;
        }
        if (batch.Count > 0) await AddAsync(batch, null, ct);
        return (ready.Count, pending);
    }

    private async Task<Delivery> ReadAsync(string workFile, CancellationToken ct)
    {
        var max = await MaxBytesAsync(ct);
        var file = new FileInfo(workFile);
        if (file.LinkTarget is not null) throw new IOException(workFile + " -> " + file.LinkTarget);
        var length = file.Length;
        return new Delivery { Key = KeyOf(workFile), SourceRef = workFile, Name = InputFiles.OriginalName(workFile), Bytes = length > max ? [] : await File.ReadAllBytesAsync(workFile, ct), Error = length > max ? TooLarge(length, max) : null };
    }

    /// <summary>Niemand hat die Datei offen. Alles andere, was am Öffnen hindert, wirft: Warten hülfe nicht.</summary>
    private static bool IsFree(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (IOException ex) when (ex is not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException) && IsInUse(ex))
        {
            return false;
        }
    }

    /// <summary>Sharing- und Lock-Verletzung unter Windows, EAGAIN unter Linux und macOS.</summary>
    private static bool IsInUse(IOException ex) => OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) is 32 or 33 : ex.HResult is 11 or 35;
}

/// <summary>TCP-Eingang: hört auf einem Port und liest Nachrichten.</summary>
internal sealed class TcpReader(SourceHost host, ActiveAutomation automation) : SourceReader(host, automation)
{
    /// <summary>Verbindungen einer Automatik insgesamt.</summary>
    public const int MaxConnections = 50;

    /// <summary>Verbindungen eines Absenders; ein einzelnes Gerät soll nicht alle belegen können.</summary>
    public const int MaxPerSender = 30;

    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);

    /// <summary>So lange darf eine begonnene Nachricht stocken.</summary>
    private static readonly TimeSpan PartialLimit = TimeSpan.FromMinutes(1);

    /// <summary>So lange muss eine Verbindung still sein, bevor sie einer neuen Platz macht.</summary>
    private static readonly TimeSpan Spare = TimeSpan.FromSeconds(5);

    private readonly TcpSource _source = automation.Definition.Source.Tcp ?? new TcpSource();
    private readonly List<Connection> _open = [];
    private long _refusedAt = -1;

    /// <summary>Offene Verbindung.</summary>
    private sealed class Connection(TcpClient client, string? address)
    {
        public TcpClient Client => client;
        public string? Address => address;
        public long LastData { get; set; } = Environment.TickCount64;

        /// <summary>Eine Nachricht wird gerade angenommen oder beantwortet.</summary>
        public bool Busy { get; set; }

        /// <summary>Eine Nachricht hat begonnen, ihr Ende fehlt noch.</summary>
        public bool Partial { get; set; }

        /// <summary>Hat einer neuen Verbindung Platz gemacht.</summary>
        public bool Closed { get; set; }
    }

    public override async Task RunAsync(CancellationToken ct)
    {
        var access = await Host.Settings.GetAsync<AutomationAccessSettings>(ct);
        using var listener = Listen(access, _source.Port);
        await Reached();
        var clients = new List<Task>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            Task<TcpClient>? next = null;
            while (true)
            {
                next ??= listener.AcceptTcpClientAsync(ct).AsTask();
                if (_refusedAt >= 0)
                {
                    // Eine Weile ohne Abweisung: Der Vermerk verschwindet wieder.
                    var quiet = Host.Times.MaxPause - TimeSpan.FromMilliseconds(Environment.TickCount64 - _refusedAt);
                    if (await Task.WhenAny(next, Task.Delay(quiet > TimeSpan.Zero ? quiet : TimeSpan.Zero, ct)) != next)
                    {
                        ct.ThrowIfCancellationRequested();
                        _refusedAt = -1;
                        await Reached();
                        continue;
                    }
                }
                var client = await next;
                next = null;
                clients.RemoveAll(c => c.IsCompleted);
                if (await AdmitAsync(client) is { } connection) clients.Add(Task.Run(() => ServeAsync(connection, stop.Token), CancellationToken.None));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(clients).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// Nimmt eine Verbindung an, wenn Platz ist. Ist alles belegt, macht die am längsten stille Platz; beschäftigte werden nie getrennt. Sonst wird
    /// die neue geschlossen, damit ihr Absender es gleich merkt, und die Automatik zeigt es.
    /// </summary>
    private async Task<Connection?> AdmitAsync(TcpClient client)
    {
        var address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address is { } ip ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : null;
        if (!Networks.Allows(_source.Networks, address))
        {
            Host.Log.LogWarning("Automatik {Automation}: Verbindung von {Address} abgewiesen, Adresse nicht erlaubt.", Automation.Name, address);
            client.Dispose();
            return null;
        }
        int limit;
        lock (_open)
        {
            limit = _open.Count(c => c.Address == address) >= MaxPerSender ? MaxPerSender : MaxConnections;
            var crowd = limit == MaxPerSender ? _open.Where(c => c.Address == address) : _open.Count >= MaxConnections ? _open : null;
            var oldest = crowd?.Where(c => !c.Busy && Environment.TickCount64 - c.LastData >= (c.Partial ? PartialLimit : Spare).TotalMilliseconds).MinBy(c => c.LastData);
            if (crowd is null || oldest is not null)
            {
                if (oldest is not null)
                {
                    oldest.Closed = true;
                    _open.Remove(oldest);
                    oldest.Client.Close();
                }
                var connection = new Connection(client, address);
                _open.Add(connection);
                return connection;
            }
        }
        client.Dispose();
        if (_refusedAt < 0) Host.Log.LogWarning("Automatik {Automation}: Verbindung von {Address} abgewiesen, alle {Limit} sind belegt.", Automation.Name, address, limit);
        _refusedAt = Environment.TickCount64;
        await Trouble(AutomationErrors.ConnectionsFull.With(("max", limit), ("address", address)));
        return null;
    }

    /// <summary>Öffnet den Port; wirft SET-6113, wenn er belegt oder nicht erlaubt ist.</summary>
    public static TcpListener Listen(AutomationAccessSettings access, int port)
    {
        if (port < access.TcpFrom || port > access.TcpTo || !IPAddress.TryParse(access.TcpAddress, out var address)) throw AutomationErrors.PortUnavailable.With(("port", port), ("detail", ""));
        var listener = new TcpListener(address, port);
        try
        {
            if (OperatingSystem.IsWindows()) listener.ExclusiveAddressUse = true;
            listener.Start(MaxConnections);
            return listener;
        }
        catch (SocketException ex)
        {
            listener.Dispose();
            throw AutomationErrors.PortUnavailable.With(("port", port), ("detail", ex.Message));
        }
    }

    private async Task ServeAsync(Connection connection, CancellationToken ct)
    {
        try
        {
            using var _ = connection.Client;
            connection.Client.NoDelay = true;
            await using var stream = connection.Client.GetStream();
            await ReadAsync(connection, stream, ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException || (ex is InvalidOperationException && connection.Closed))
        {
            // Der Sender ist weg, die Verbindung hat Platz gemacht oder die Automatik hält an. Angenommenes ist gespeichert.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Host.Log.LogWarning("Automatik {Automation}: Nachricht konnte nicht angenommen werden: {Message}", Automation.Name, ex.Message);
        }
        finally
        {
            lock (_open) _open.Remove(connection);
        }
    }

    private async Task ReadAsync(Connection connection, NetworkStream stream, CancellationToken ct)
    {
        var address = connection.Address;
        var max = await MaxBytesAsync(ct);
        var frames = new MessageSplitter(_source);
        var buffer = new byte[32 * 1024];
        var stalled = false;
        while (true)
        {
            int read;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var idle = _source.End == MessageEnd.Idle && frames.Pending > 0;
                // Endet eine Nachricht erst mit der Verbindung, ist eine Pause nichts Besonderes.
                limit.CancelAfter(idle ? TimeSpan.FromMilliseconds(_source.IdleMilliseconds) : frames.Pending > 0 && _source.End != MessageEnd.Close ? PartialLimit : IdleLimit);
                try
                {
                    read = await stream.ReadAsync(buffer, limit.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && idle)
                {
                    if (!Begin(connection)) return;
                    await TakeAsync(stream, frames.Rest(), address, null, ct);
                    End(connection, partial: false);
                    continue;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && frames.Pending > 0)
                {
                    (read, stalled) = (0, true);
                }
            }
            if (!Begin(connection)) return;
            if (read == 0) break;
            foreach (var message in frames.Add(buffer.AsSpan(0, read))) await TakeAsync(stream, message, address, null, ct);
            if (frames.Pending > max)
            {
                await TakeAsync(stream, [], address, TooLarge(frames.Pending, max), ct);
                return;
            }
            End(connection, frames.Pending > 0);
        }
        if (frames.IsBlank) return;
        // Ohne vereinbartes Ende ist nicht sicher, dass alles angekommen ist; halbe Daten werden nicht gedruckt.
        await TakeAsync(stream, frames.Rest(), address, !stalled && (_source.End is MessageEnd.Close or MessageEnd.Idle) ? null : AutomationErrors.InputIncomplete.Error(), ct);
    }

    /// <summary>Ab jetzt trennt niemand diese Verbindung; <c>false</c>, wenn sie eben Platz gemacht hat.</summary>
    private bool Begin(Connection connection)
    {
        lock (_open)
        {
            (connection.LastData, connection.Busy) = (Environment.TickCount64, true);
            return !connection.Closed;
        }
    }

    private void End(Connection connection, bool partial)
    {
        lock (_open) (connection.LastData, connection.Busy, connection.Partial) = (Environment.TickCount64, false, partial);
    }

    private async Task TakeAsync(NetworkStream stream, byte[] message, string? address, ApiException? error, CancellationToken ct)
    {
        string? id = null;
        ApiException? refused = null;
        try
        {
            id = (await AddAsync([new Delivery { Key = "tcp:" + Ids.New(), Bytes = message, Sender = address, Error = error }], null, ct))[0].RunId;
        }
        catch (ApiException ex)
        {
            refused = ex;
        }
        if (!_source.Answer) return;
        var answer = await Host.Answers.AnswerAsync(Automation, id, refused, ct);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(SpecialCharacters.Decode(answer.Text) + (answer.IsJson ? "\r\n" : "")), ct);
    }
}

/// <summary>Zerlegt einen Datenstrom in Nachrichten.</summary>
internal sealed class MessageSplitter(TcpSource source)
{
    private readonly byte[] _end = source.End == MessageEnd.Text ? Encoding.UTF8.GetBytes(SpecialCharacters.Decode(source.EndText)) : [];
    private readonly List<byte> _data = [];
    private int _searched;

    /// <summary>Bytes, die noch zu keiner fertigen Nachricht gehören.</summary>
    public int Pending => _data.Count;

    /// <summary>Es fehlt nichts als Leerraum.</summary>
    public bool IsBlank => _data.All(b => b is 9 or 10 or 13 or 32 or 0);

    /// <summary>Nimmt Bytes auf und liefert fertige Nachrichten.</summary>
    public IReadOnlyList<byte[]> Add(ReadOnlySpan<byte> bytes)
    {
        _data.AddRange(bytes);
        var messages = new List<byte[]>();
        while (Next() is { } message) if (message.Length > 0) messages.Add(message);
        return messages;
    }

    /// <summary>Alles Übrige als Nachricht.</summary>
    public byte[] Rest()
    {
        var rest = _data.ToArray();
        _data.Clear();
        _searched = 0;
        return rest;
    }

    private byte[]? Next()
    {
        if (source.End == MessageEnd.Length && _data.Count >= source.Length) return Take(source.Length, 0);
        if (source.End != MessageEnd.Text || _end.Length == 0) return null;
        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_data);
        var at = span[_searched..].IndexOf(_end);
        if (at >= 0) return Take(_searched + at, _end.Length);
        _searched = Math.Max(0, _data.Count - _end.Length + 1);
        return null;
    }

    private byte[] Take(int count, int skip)
    {
        var message = _data.GetRange(0, count).ToArray();
        _data.RemoveRange(0, count + skip);
        _searched = 0;
        return message;
    }
}

/// <summary>Tabelle einer Datenbank: neue Zeilen nach Schlüssel, nach Kennzeichen, oder alle Zeilen mit Löschen danach.</summary>
internal sealed partial class DatabaseReader(SourceHost host, ActiveAutomation automation) : SourceReader(host, automation)
{
    private const int MaxRows = 200;

    /// <summary>So weit wird nachgesehen, ob die Tabelle eine Zeile noch abgibt.</summary>
    private const int MaxOffered = 20_000;

    /// <summary>In diesem Lauf wurde schon eine Zeile über ihren Schlüssel wiedergefunden.</summary>
    private bool _verified;

    private readonly DatabaseTableSource _source = automation.Definition.Source.Database ?? new DatabaseTableSource();
    private readonly string _identity = IdentityOf(automation.Definition.Source.Database ?? new DatabaseTableSource());

    /// <summary>Merker gelten für genau diese Tabelle und Spalte; zeigt die Automatik auf eine andere, beginnt sie dort neu.</summary>
    private sealed record Bookmark(string Source, string Value);

    /// <summary>Schlüssel der Zeile aus dem Verweis einer Ausführung; <c>null</c>, wenn er zu einer anderen Tabelle gehört.</summary>
    public static string? KeyOf(DatabaseTableSource source, string reference) => IdentityOf(source) is var identity && reference.StartsWith(identity + ":", StringComparison.Ordinal) ? reference[(identity.Length + 1)..] : null;

    private static string IdentityOf(DatabaseTableSource source) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{source.ConnectionId}\n{source.Table.ToUpperInvariant()}\n{source.KeyColumn.ToUpperInvariant()}")))[..16];

    public override async Task RunAsync(CancellationToken ct)
    {
        var connections = Host.Connections ?? throw VariablesErrors.ConnectionUnknown.With(("name", _source.ConnectionId));
        while (true)
        {
            await RoomAsync(ct);
            var count = _source.Selection == RowSelection.Key ? await NewAsync(connections, ct) : await OpenAsync(connections, ct);
            await Reached();
            if (count < MaxRows) await Task.Delay(TimeSpan.FromSeconds(_source.PollSeconds), ct);
        }
    }

    /// <summary>Zeilen mit größerem Schlüssel als beim letzten Mal; der Merker steht in derselben Transaktion wie die Ausführungen.</summary>
    private async Task<int> NewAsync(IDataConnections connections, CancellationToken ct)
    {
        var bookmark = SetzereiJson.Read<Bookmark>(await Host.Active.BookmarkAsync(Automation.Id, ct));
        if (bookmark?.Source != _identity) bookmark = null;
        if (bookmark is null && _source.SkipExisting)
        {
            var newest = await connections.ReadAsync(_source.ConnectionId, new DataQuery { Unattended = true, Table = _source.Table, OrderBy = _source.KeyColumn, KeyColumn = _source.KeyColumn, Descending = true, Limit = 1 }, ct);
            RequireNumber(newest);
            // Eine leere Tabelle hat noch keinen größten Schlüssel; dann ist die erste Zeile neu.
            bookmark = new Bookmark(_identity, newest.Rows.Count == 0 ? "" : KeysOf(newest, _source)[0] ?? "");
            await Host.Runs.WriteAsync(tx => ActiveStore.SetBookmarkAsync(tx, Automation.Id, SetzereiJson.Write(bookmark)), ct);
        }
        var rows = await connections.ReadAsync(_source.ConnectionId, new DataQuery
        {
            Unattended = true, Table = _source.Table, OrderBy = _source.KeyColumn, KeyColumn = _source.KeyColumn, Limit = MaxRows, Where = bookmark is { Value.Length: > 0 } ? [new DataCondition(_source.KeyColumn, bookmark.Value, DataComparison.Greater)] : [],
        }, ct);
        if (rows.Rows.Count == 0) return 0;
        RequireNumber(rows);
        var keys = KeysOf(rows, _source);
        RequireUnique(keys);
        var last = new Bookmark(_identity, keys[^1] ?? "");
        await AddAsync([.. rows.Rows.Select((r, i) => DeliveryOf(rows, r, keys[i]))], tx => ActiveStore.SetBookmarkAsync(tx, Automation.Id, SetzereiJson.Write(last)), ct);
        return rows.Rows.Count;
    }

    /// <summary>Zeilen, die noch offen sind. Was schon in Arbeit ist, erkennt der Schlüssel der Abgabe.</summary>
    private async Task<int> OpenAsync(IDataConnections connections, CancellationToken ct)
    {
        // Ließ sich eine gedruckte Zeile nicht kennzeichnen, träfe das auch die nächsten: Erst muss es wieder gehen.
        if (await Host.Runs.UnsettledRowAsync(Automation.Id, ct) is { } unsettled) throw unsettled;
        var (known, _) = await Host.Runs.OpenDeliveriesAsync(Automation.Id, ct); // vor dem Lesen, siehe dort
        var rows = await connections.ReadAsync(_source.ConnectionId, Open(_source, MaxRows * 5), ct);
        var keys = KeysOf(rows, _source);
        RequireUnique(keys);
        var fresh = rows.Rows.Select((r, i) => (Row: r, Key: keys[i])).Where(r => !known.Contains(KeyText(r.Key))).Take(MaxRows).ToList();
        if (fresh.Count == 0) return 0;
        var deliveries = fresh.Select(r => DeliveryOf(rows, r.Row, r.Key)).ToList();
        if (!_verified)
        {
            // Vor dem ersten Druck, nicht danach: Eine Spalte, deren Werte sich nicht wiederfinden lassen, taugt nicht als Schlüssel.
            await RequireFoundAsync(connections, _source, fresh[0].Key!, ct);
            _verified = true;
        }
        await AddAsync(deliveries, null, ct);
        return fresh.Count;
    }

    /// <summary>Zeilen, die die Tabelle gerade abgibt.</summary>
    private static DataQuery Open(DatabaseTableSource source, int limit) => new()
    {
        Unattended = true, Table = source.Table, OrderBy = source.KeyColumn, KeyColumn = source.KeyColumn, Limit = limit, Where = source.Selection == RowSelection.Flag ? [new DataCondition(source.FlagColumn, source.FlagNew)] : [],
    };

    /// <summary>Gibt die Tabelle diese Zeile noch ab? Bei sehr vielen offenen Zeilen im Zweifel ja.</summary>
    public static async Task<bool> IsOfferedAsync(IDataConnections connections, DatabaseTableSource source, string key, CancellationToken ct)
    {
        var rows = await connections.ReadAsync(source.ConnectionId, Open(source, MaxOffered), ct);
        return rows.Rows.Count >= MaxOffered || KeysOf(rows, source).Contains(key, StringComparer.Ordinal);
    }

    /// <summary>Verlangt, dass eine gelesene Zeile über ihren Schlüssel genau einmal zu finden ist: SET-6127 oder SET-6128.</summary>
    public static async Task RequireFoundAsync(IDataConnections connections, DatabaseTableSource source, string key, CancellationToken ct)
    {
        var count = await connections.CountAsync(source.ConnectionId, source.Table, new Dictionary<string, string> { [source.KeyColumn] = key }, ct);
        if (count != 1) throw NotSingle(source, key, count);
    }

    /// <summary>Fehler zu einem Schlüssel, der keine oder mehrere Zeilen trifft.</summary>
    public static ApiException NotSingle(DatabaseTableSource source, string key, int count) => (count == 0 ? AutomationErrors.RowNotFound : AutomationErrors.KeyNotUnique).With(("column", source.KeyColumn), ("value", key));

    /// <summary>Ungekürzte Schlüssel der Zeilen.</summary>
    public static IReadOnlyList<string?> KeysOf(DataRows rows, DatabaseTableSource source) => rows.Keys ?? (KeyIndex(rows, source) is var at ? [.. rows.Rows.Select(r => r[at])] : []);

    /// <summary>Zwei Zeilen mit demselben Schlüssel wären eine Eingabe: Eine bliebe ungedruckt und gälte doch als erledigt.</summary>
    private void RequireUnique(IReadOnlyList<string?> keys)
    {
        if (keys.GroupBy(k => k, StringComparer.Ordinal).FirstOrDefault(g => g.Key is { Length: > 0 } && g.Count() > 1) is { } twice) throw NotSingle(_source, twice.Key!, twice.Count());
    }

    private string KeyText(string? key) => $"row:{_identity}:{key}";

    private Delivery DeliveryOf(DataRows rows, IReadOnlyList<string?> row, string? key)
    {
        if (string.IsNullOrEmpty(key)) throw VariablesErrors.ColumnValue.With(("column", _source.KeyColumn), ("value", ""));
        // Auch eine Rückmeldung findet die Zeile nur mit dem ungekürzten Schlüssel wieder.
        var at = KeyIndex(rows, _source);
        var exact = row.Select((value, i) => i == at ? key : value).ToList();
        return new Delivery { Key = KeyText(key), SourceRef = $"{_identity}:{key}", Name = $"{_source.KeyColumn} {key}", Bytes = RowsToJson(rows, [exact]) };
    }

    private static int KeyIndex(DataRows rows, DatabaseTableSource source)
    {
        for (var i = 0; i < rows.Columns.Count; i++) if (rows.Columns[i].Name.Equals(source.KeyColumn, StringComparison.OrdinalIgnoreCase)) return i;
        throw VariablesErrors.ColumnMissing.With(("table", source.Table), ("column", source.KeyColumn));
    }

    /// <summary>„Größer als“ ist nur bei Zahlen auf jeder Datenbank dasselbe; Texte sortiert jede nach eigenen Regeln.</summary>
    private void RequireNumber(DataRows rows)
    {
        if (rows.Columns[KeyIndex(rows, _source)].Type != DatabaseFieldType.Number) throw AutomationErrors.KeyNotNumber.With(("column", _source.KeyColumn));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?\z")]
    private static partial System.Text.RegularExpressions.Regex JsonNumber();

    /// <summary>Zeilen als JSON, damit sie wie jede andere Eingabe gespeichert, angesehen und wiederholt werden können.</summary>
    public static byte[] RowsToJson(DataRows rows, IReadOnlyList<IReadOnlyList<string?>> selected)
    {
        using var stream = new MemoryStream();
        using (var json = new System.Text.Json.Utf8JsonWriter(stream, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartArray();
            foreach (var row in selected)
            {
                json.WriteStartObject();
                for (var i = 0; i < rows.Columns.Count && i < row.Count; i++)
                {
                    // Zahlen bleiben Zahlen: Nur so ist später klar, dass „1.000“ aus einer Zahlenspalte eins heißt und nicht tausend.
                    if (rows.Columns[i].Type == DatabaseFieldType.Number && row[i] is { } number && JsonNumber().IsMatch(number))
                    {
                        json.WritePropertyName(rows.Columns[i].Name);
                        json.WriteRawValue(number, skipInputValidation: true);
                    }
                    else json.WriteString(rows.Columns[i].Name, row[i] ?? "");
                }
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        return stream.ToArray();
    }
}

/// <summary>Zeitplan, mit oder ohne Daten aus einer Verbindung.</summary>
internal sealed class ScheduleReader(SourceHost host, ActiveAutomation automation) : SourceReader(host, automation)
{
    /// <summary>Zeilen je Termin.</summary>
    public const int MaxRows = 20_000;

    /// <summary>So viel Verspätung gilt noch als pünktlich, z. B. bei einem Neustart des Servers.</summary>
    private static readonly TimeSpan Late = TimeSpan.FromMinutes(5);

    private readonly ScheduleSource _source = automation.Definition.Source.Schedule ?? new ScheduleSource();

    private sealed record Bookmark(string Plan, DateTimeOffset Next);

    public override async Task RunAsync(CancellationToken ct)
    {
        while (true)
        {
            var zone = (await Host.Settings.GetAsync<GeneralSettings>(ct)).Zone();
            var plan = SetzereiJson.Write(new { _source.Kind, _source.Minutes, _source.Times, _source.Days, zone = zone.Id });
            var bookmark = SetzereiJson.Read<Bookmark>(await Host.Active.BookmarkAsync(Automation.Id, ct));
            if (bookmark?.Plan != plan)
            {
                if (Schedules.Next(_source, Host.Clock.Now, zone) is not { } first) return;
                bookmark = new Bookmark(plan, first);
                await Host.Runs.WriteAsync(tx => ActiveStore.SetBookmarkAsync(tx, Automation.Id, SetzereiJson.Write(bookmark)), ct);
            }
            await Reached();
            var wait = bookmark.Next - Host.Clock.Now;
            if (wait > TimeSpan.Zero)
            {
                // Kurze Schritte, damit eine gestellte Uhr oder Sommerzeit nichts verschiebt.
                await Task.Delay(wait < TimeSpan.FromSeconds(30) ? wait : TimeSpan.FromSeconds(30), Host.Clock.Time, ct);
                continue;
            }
            // Verpasste Termine werden höchstens einmal nachgeholt, nie einzeln.
            var next = bookmark.Next;
            while (Schedules.Next(_source, next, zone) is { } later)
            {
                if (later > Host.Clock.Now)
                {
                    next = later;
                    break;
                }
                next = later;
            }
            var following = new Bookmark(plan, next);
            if (wait < -Late && !_source.CatchUp)
            {
                await Host.Runs.WriteAsync(tx => ActiveStore.SetBookmarkAsync(tx, Automation.Id, SetzereiJson.Write(following)), ct);
                continue;
            }
            var bytes = await DataAsync(ct);
            await AddAsync([new Delivery { Key = $"time:{bookmark.Next.ToUnixTimeSeconds()}", Name = _source.ConnectionId is null ? null : _source.Table, Bytes = bytes, IgnoreContent = true }], tx => ActiveStore.SetBookmarkAsync(tx, Automation.Id, SetzereiJson.Write(following)), ct);
        }
    }

    private async Task<byte[]> DataAsync(CancellationToken ct)
    {
        if (_source.ConnectionId is not { } connection) return [];
        if (Host.Connections is null) throw VariablesErrors.ConnectionUnknown.With(("name", connection));
        var rows = await Host.Connections.ReadAsync(connection, new DataQuery { Unattended = true, Table = _source.Table ?? "", Limit = MaxRows }, ct);
        return DatabaseReader.RowsToJson(rows, rows.Rows);
    }
}

/// <summary>Postfach über IMAP.</summary>
internal sealed class MailReader(SourceHost host, ActiveAutomation automation) : SourceReader(host, automation)
{
    private const int MaxMessages = 50;

    private readonly MailSource _source = automation.Definition.Source.Mail ?? new MailSource();

    /// <summary>Mails ohne passenden Absender oder Anhang; sie bleiben ungelesen und werden nur einmal angesehen.</summary>
    private readonly HashSet<(uint, uint)> _ignored = [];

    /// <summary>Nummer der Mail aus dem Verweis einer Ausführung.</summary>
    public static (uint Validity, uint Uid)? UidOf(string? reference) =>
        reference?.Split(':') is [var validity, var uid] && uint.TryParse(validity, CultureInfo.InvariantCulture, out var v) && uint.TryParse(uid, CultureInfo.InvariantCulture, out var u) ? (v, u) : null;

    public override async Task RunAsync(CancellationToken ct)
    {
        while (true)
        {
            await RoomAsync(ct);
            var count = await PassAsync(ct);
            await Reached();
            if (count < MaxMessages) await Task.Delay(TimeSpan.FromSeconds(_source.PollSeconds), ct);
        }
    }

    private async Task<int> PassAsync(CancellationToken ct)
    {
        var password = Automation.Password is { } cipher ? Host.Secrets.Unprotect(ActiveStore.PasswordPurpose, cipher) : null;
        var max = await MaxBytesAsync(ct);
        await using var session = await Mailbox.OpenAsync(await Host.Settings.GetAsync<AutomationAccessSettings>(ct), _source, password, write: false, Host.Times.Mail, Host.Log, ct);
        try
        {
            var validity = session.Folder.UidValidity;
            var (_, known) = await Host.Runs.OpenDeliveriesAsync(Automation.Id, ct); // vor dem Lesen, siehe dort
            var unseen = (await session.UnseenAsync(ct)).Where(u => !_ignored.Contains((validity, u.Id))).OrderBy(u => u.Id).ToList();
            if (unseen.Count == 0) return 0;
            var fresh = unseen.Where(u => !known.Contains($"{validity}:{u.Id}")).Take(MaxMessages).ToList();
            if (fresh.Count == 0) return 0;
            foreach (var summary in await session.Folder.FetchAsync(fresh, MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Size, ct))
            {
                var reference = $"{validity}:{summary.UniqueId.Id}";
                var sender = summary.Envelope?.From.Mailboxes.FirstOrDefault()?.Address ?? "";
                var subject = summary.Envelope?.Subject ?? "";
                if (!Mailbox.IsAllowed(_source.Senders, sender) || (_source.Subject is { Length: > 0 } wanted && !subject.Contains(wanted, StringComparison.OrdinalIgnoreCase)))
                {
                    Ignore(validity, summary.UniqueId.Id);
                    continue;
                }
                Delivery Of(int index, string? name, byte[] bytes, ApiException? error) => new() { Key = $"mail:{reference}:{index}", SourceRef = reference, Name = name ?? subject, Sender = sender, Subject = subject, Bytes = bytes, Error = error };
                // Anhänge sind im Netz um ein Drittel größer; das Doppelte ist sicher zu viel.
                if (summary.Size > max * 2)
                {
                    await AddAsync([Of(0, null, [], TooLarge(summary.Size ?? 0, max))], null, ct);
                    continue;
                }
                using var message = await session.Folder.GetMessageAsync(summary.UniqueId, ct);
                var contents = Mailbox.Contents(message, _source);
                if (contents.Count == 0)
                {
                    Ignore(validity, summary.UniqueId.Id);
                    continue;
                }
                await AddAsync([.. contents.Select((c, i) => Of(i, c.Name, c.Bytes.LongLength > max ? [] : c.Bytes, c.Bytes.LongLength > max ? TooLarge(c.Bytes.LongLength, max) : null))], null, ct);
            }
            return fresh.Count;
        }
        catch (Exception ex) when (Mailbox.IsFailure(ex, ct))
        {
            throw Mailbox.Translate(ex, _source, _source.Folder, Host.Times.Mail, Host.Log);
        }
    }

    private void Ignore(uint validity, uint uid)
    {
        if (_ignored.Count > 100_000) _ignored.Clear();
        _ignored.Add((validity, uid));
    }
}
