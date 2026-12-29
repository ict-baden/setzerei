// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Setzerei.Core.Demo;

/// <summary>Wie sich der simulierte Drucker auf neue Verbindungen verhält.</summary>
public enum SimulatorMode
{
    /// <summary>Nimmt alles an.</summary>
    Normal,

    /// <summary>Lehnt Verbindungen ab, als wäre das Gerät aus.</summary>
    Refuse,

    /// <summary>Nimmt die Verbindung an, liest und antwortet aber nie.</summary>
    Hang,

    /// <summary>
    /// Liest nach <see cref="PrinterSimulator.AbortAfterBytes"/> Bytes einer Verbindung nicht weiter, bis der Modus wechselt; dann liest er den
    /// Rest noch, falls es ihn gibt.
    /// </summary>
    Stall,

    /// <summary>Bricht die Verbindung hart ab, nachdem <see cref="PrinterSimulator.AbortAfterBytes"/> Bytes angekommen sind.</summary>
    Abort,
}

/// <summary>Beim Simulator angekommene Druckdaten einer Verbindung.</summary>
/// <param name="Data">Bytes ohne Statusabfragen.</param>
/// <param name="ReceivedAt">Ende der Verbindung.</param>
/// <param name="Complete">Vom Sender ordentlich beendet.</param>
/// <param name="Labels">Zahl der Etiketten nach <c>^XZ</c> und <c>^PQ</c>.</param>
public sealed record SimulatedJob(byte[] Data, DateTimeOffset ReceivedAt, bool Complete, int Labels)
{
    /// <summary>Druckdaten als Text (Latin-1, verlustfrei).</summary>
    public string Text => Encoding.Latin1.GetString(Data);
}

/// <summary>
/// Drucker aus Software für Demo und Tests: hört nur auf <c>127.0.0.1</c>, nimmt Druckdaten an, beantwortet die ZPL-Statusabfragen
/// <c>~HS</c> und <c>~HQES</c> und macht auf Wunsch Fehler. Wie ein echtes Gerät hat er einen Puffer für alle Verbindungen zusammen: Was er
/// gerade nicht drucken kann, wartet darin, ein angefangenes Format bleibt offen, und <c>~JA</c> verwirft alles.
/// </summary>
public sealed partial class PrinterSimulator : IAsyncDisposable
{
    private const int MaxKept = 1000;
    private const int MaxJobBytes = 64 * 1024 * 1024;
    private static readonly byte[][] Queries = [.. new[] { "~HS", "~HQES" }.Select(Encoding.ASCII.GetBytes)];

    private readonly Lock _lock = new();
    private readonly List<SimulatedJob> _jobs = [];
    private readonly HashSet<Task> _connections = [];
    private readonly List<string> _printed = [];
    private readonly Queue<string> _waiting = new();
    private readonly StringBuilder _format = new();
    private TaskCompletionSource _flowing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private Socket? _listener;
    private Socket? _reserved;
    private Task _accepting = Task.CompletedTask;
    private SimulatorMode _mode;
    private long _labels;
    private int _open;
    private int _mostOpen;

    private PrinterSimulator(string name) => Name = name;

    /// <summary>Name.</summary>
    public string Name { get; }

    /// <summary>Port auf <c>127.0.0.1</c>; bleibt für die Lebensdauer gleich.</summary>
    public int Port { get; private set; }

    /// <summary>Adresse <c>127.0.0.1:port</c>.</summary>
    public string Address => $"127.0.0.1:{Port}";

    /// <summary>Verhalten bei neuen Verbindungen.</summary>
    public SimulatorMode Mode
    {
        get
        {
            lock (_lock) return _mode;
        }
        set
        {
            lock (_lock)
            {
                if (_mode == value) return;
                _mode = value;
                _flowing.TrySetResult();
                _flowing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (value == SimulatorMode.Refuse)
                {
                    CloseListener();
                    _reserved = Bind(Port);
                }
                else if (_listener is null) OpenListener();
            }
        }
    }

    /// <summary>Bytes, nach denen <see cref="SimulatorMode.Abort"/> abbricht und <see cref="SimulatorMode.Stall"/> stehen bleibt; 0 = sofort nach dem Verbinden.</summary>
    public int AbortAfterBytes { get; set; }

    /// <summary>Material zu Ende.</summary>
    public bool PaperOut { get; set; }

    /// <summary>Druckkopf offen.</summary>
    public bool HeadOpen { get; set; }

    /// <summary>Farbband zu Ende.</summary>
    public bool RibbonOut { get; set; }

    /// <summary>Material geht zur Neige: eine Warnung, gedruckt wird weiter.</summary>
    public bool MaterialLow { get; set; }

    /// <summary>Angehalten.</summary>
    public bool Paused { get; set; }

    /// <summary>Beantwortet Statusabfragen; sonst schweigt er dazu wie ein älteres Gerät.</summary>
    public bool AnswersStatus { get; set; } = true;

    /// <summary>Verzögerung vor jedem Lesen, um langsame Geräte nachzustellen.</summary>
    public TimeSpan ReadDelay { get; set; }

    /// <summary>Angekommene Druckdaten in zeitlicher Reihenfolge, höchstens die letzten 1000.</summary>
    public IReadOnlyList<SimulatedJob> Jobs
    {
        get
        {
            lock (_lock) return [.. _jobs];
        }
    }

    /// <summary>Tatsächlich gedruckte Formate (<c>^XA</c> bis <c>^XZ</c>) in ihrer Reihenfolge, höchstens die letzten 1000.</summary>
    public IReadOnlyList<string> Printed
    {
        get
        {
            lock (_lock)
            {
                Print();
                return [.. _printed];
            }
        }
    }

    /// <summary>Formate im Puffer, die noch nicht gedruckt sind.</summary>
    public int Buffered
    {
        get
        {
            lock (_lock)
            {
                Print();
                return _waiting.Count;
            }
        }
    }

    /// <summary>Etiketten seit dem Start.</summary>
    public long Labels => Interlocked.Read(ref _labels);

    /// <summary>Verbindungen, die gerade offen sind. Vom Schließen erfährt der Simulator erst beim nächsten Lesen.</summary>
    public int OpenConnections => Volatile.Read(ref _open);

    /// <summary>Höchste Zahl gleichzeitiger Verbindungen; echte Geräte vertragen meist nur eine.</summary>
    public int MostConnections => Volatile.Read(ref _mostOpen);

    /// <summary>Wird nach jeder Verbindung mit Druckdaten ausgelöst.</summary>
    public event Action<SimulatedJob>? Received;

    /// <summary>Startet einen Simulator auf einem freien Port.</summary>
    public static PrinterSimulator Start(string name = "Simulator", int port = 0)
    {
        var simulator = new PrinterSimulator(name) { Port = port };
        lock (simulator._lock) simulator.OpenListener();
        return simulator;
    }

    /// <summary>Wartet, bis so viele Druckdaten angekommen sind; wirft nach Ablauf der Zeit.</summary>
    public async Task<IReadOnlyList<SimulatedJob>> WaitForJobsAsync(int count, TimeSpan timeout, CancellationToken ct = default)
    {
        var arrived = new SemaphoreSlim(0);
        void Signal(SimulatedJob job) => arrived.Release();
        Received += Signal;
        try
        {
            var until = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            while (true)
            {
                var jobs = Jobs;
                if (jobs.Count >= count) return jobs;
                var left = until - Environment.TickCount64;
                if (left <= 0) throw new TimeoutException($"{Name}: {jobs.Count} statt {count} Aufträge angekommen.");
                await arrived.WaitAsync(TimeSpan.FromMilliseconds(left), ct);
            }
        }
        finally
        {
            Received -= Signal;
        }
    }

    /// <summary>Vergisst angekommene Druckdaten.</summary>
    public void Clear()
    {
        lock (_lock) _jobs.Clear();
    }

    /// <summary>Schaltet das Gerät aus und wieder ein: Der Puffer ist danach leer.</summary>
    public void PowerCycle()
    {
        lock (_lock) Discard();
    }

    /// <summary>Beendet den Simulator.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        await _stop.CancelAsync();
        Task[] running;
        lock (_lock)
        {
            CloseListener();
            _reserved?.Dispose();
            running = [.. _connections, _accepting];
        }
        await Task.WhenAll(running);
        _stop.Dispose();
    }

    private void OpenListener()
    {
        var listener = _reserved ?? Bind(Port);
        _reserved = null;
        listener.Listen();
        Port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        _listener = listener;
        _accepting = AcceptAsync(listener);
    }

    private void CloseListener()
    {
        _listener?.Dispose();
        _listener = null;
    }

    /// <summary>
    /// Belegt den Port, ohne schon zuzuhören: Verbindungen lehnt das Betriebssystem dann ab, vergibt den Port aber an niemand anderen. Sonst
    /// bekäme ihn der nächste Simulator oder ein fremdes Programm, und dort kämen die Druckdaten an.
    /// </summary>
    private static Socket Bind(int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task AcceptAsync(Socket listener)
    {
        await Task.Yield();
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = new TcpClient { Client = await listener.AcceptAsync(_stop.Token) };
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                return; // Simulator beendet oder auf „ablehnen“ gestellt
            }
            var connection = HandleAsync(client);
            lock (_lock) _connections.Add(connection);
            _ = connection.ContinueWith(
                done =>
                {
                    lock (_lock) _connections.Remove(done);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        var data = new MemoryStream();
        var (complete, abort) = (false, false);
        var open = Interlocked.Increment(ref _open);
        for (var most = Volatile.Read(ref _mostOpen); open > most; most = Volatile.Read(ref _mostOpen)) Interlocked.CompareExchange(ref _mostOpen, open, most);
        try
        {
            var mode = Mode;
            if (mode == SimulatorMode.Hang)
            {
                await Task.Delay(Timeout.Infinite, _stop.Token);
                return;
            }
            var stream = client.GetStream();
            var buffer = new byte[16 * 1024];
            long total = 0;
            while (true)
            {
                if (mode == SimulatorMode.Abort && total >= AbortAfterBytes)
                {
                    abort = true;
                    return;
                }
                while (mode == SimulatorMode.Stall && total >= AbortAfterBytes)
                {
                    Task flowing;
                    lock (_lock) (flowing, mode) = (_flowing.Task, _mode);
                    if (mode == SimulatorMode.Stall) await flowing.WaitAsync(_stop.Token);
                }
                if (ReadDelay > TimeSpan.Zero) await Task.Delay(ReadDelay, _stop.Token);
                var wanted = mode is SimulatorMode.Abort or SimulatorMode.Stall ? (int)Math.Min(buffer.Length, AbortAfterBytes - total) : buffer.Length;
                var read = await stream.ReadAsync(buffer.AsMemory(0, wanted), _stop.Token);
                if (read == 0)
                {
                    complete = true;
                    return;
                }
                total += read;
                if (total > MaxJobBytes) return;
                data.Write(buffer, 0, read);
                Receive(Encoding.Latin1.GetString(buffer, 0, read));
                await AnswerAsync(stream, data);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Gegenseite weg oder Simulator beendet: Der unvollständige Rest wird unten vermerkt.
        }
        finally
        {
            Interlocked.Decrement(ref _open);
            Keep(data.ToArray(), complete);
            // Erst nach dem Vermerken, damit der Absender beim Ende der Verbindung sicher ist, dass sein Auftrag zählt.
            if (abort) client.Client.Close(0); // nur RST; Dispose schickte davor ein FIN, und das liest der Absender als ordentliches Ende
            client.Dispose();
        }
    }

    /// <summary>Beantwortet Statusabfragen am Ende der Daten und nimmt sie aus den Druckdaten heraus.</summary>
    private async Task AnswerAsync(NetworkStream stream, MemoryStream data)
    {
        while (true)
        {
            var bytes = data.GetBuffer().AsMemory(0, (int)data.Length);
            var end = bytes.Span.TrimEnd("\r\n"u8).Length;
            var query = Queries.FirstOrDefault(q => bytes.Span[..end].EndsWith(q));
            if (query is null) return;
            data.SetLength(end - query.Length);
            if (AnswersStatus) await stream.WriteAsync(Encoding.ASCII.GetBytes(query.Length == 3 ? HostStatus() : ExtendedStatus()), _stop.Token);
        }
    }

    /// <summary>Nimmt Daten in den gemeinsamen Puffer auf und druckt, was fertig ist.</summary>
    private void Receive(string text)
    {
        lock (_lock)
        {
            _format.Append(text).Replace("~HS", "").Replace("~HQES", ""); // Abfragen gehören zu keinem Format
            for (var from = Math.Max(0, _format.Length - text.Length - 3); ; from = 0) // ein Befehl kann über zwei Stücke verteilt sein
            {
                var all = _format.ToString(from, _format.Length - from);
                var (clear, end) = (all.IndexOf("~JA", StringComparison.Ordinal), all.IndexOf("^XZ", StringComparison.Ordinal));
                if (clear < 0 && end < 0) break;
                if (clear >= 0 && (end < 0 || clear < end))
                {
                    Discard();
                    _format.Append(all, clear + 3, all.Length - clear - 3);
                }
                else
                {
                    var format = _format.ToString(0, from + end + 3);
                    _format.Remove(0, from + end + 3);
                    if (format.IndexOf("^XA", StringComparison.Ordinal) is >= 0 and var start) _waiting.Enqueue(format[start..]);
                }
            }
            // Außerhalb eines Formats bleibt nichts liegen; der Rest kann der Anfang von ^XA sein.
            if (_format.Length > 2 && _format.ToString(0, Math.Min(_format.Length, 64 * 1024)).IndexOf("^XA", StringComparison.Ordinal) < 0) _format.Remove(0, _format.Length - 2);
            Print();
        }
    }

    private void Print()
    {
        if (PaperOut || HeadOpen || RibbonOut || Paused) return;
        while (_waiting.TryDequeue(out var format))
        {
            if (_printed.Count >= MaxKept) _printed.RemoveAt(0);
            _printed.Add(format);
        }
    }

    private void Discard()
    {
        _format.Clear();
        _waiting.Clear();
    }

    private string HostStatus()
    {
        lock (_lock)
        {
            Print();
            var partial = _format.ToString(0, Math.Min(_format.Length, 64 * 1024)).Contains("^XA", StringComparison.Ordinal);
            return HostStatus(Math.Min(999, _waiting.Count), partial);
        }
    }

    private string HostStatus(int formats, bool partial) =>
        $"\u0002030,{Bit(PaperOut)},{Bit(Paused)},1245,{formats:000},0,0,{Bit(partial)},000,0,0,0\u0003\r\n\u0002001,0,{Bit(HeadOpen)},{Bit(RibbonOut)},1,2,4,0,00000000,1,000\u0003\r\n\u00021234,0\u0003\r\n";

    private string ExtendedStatus()
    {
        var errors = (PaperOut ? 1 : 0) | (RibbonOut ? 2 : 0) | (HeadOpen ? 4 : 0);
        return $"\u0002\r\n\r\n  PRINTER STATUS\r\n   ERRORS:         {(errors == 0 ? 0 : 1)} 00000000 {errors:X8}\r\n   WARNINGS:       {Bit(MaterialLow)} 00000000 {(MaterialLow ? 8 : 0):X8}\r\n\u0003\r\n";
    }

    private void Keep(byte[] data, bool complete)
    {
        if (data.AsSpan().Trim("\r\n"u8).IsEmpty) return; // nur Statusabfragen
        var job = new SimulatedJob(data, DateTimeOffset.UtcNow, complete, CountLabels(Encoding.Latin1.GetString(data)));
        lock (_lock)
        {
            if (_jobs.Count >= MaxKept) _jobs.RemoveAt(0);
            _jobs.Add(job);
        }
        Interlocked.Add(ref _labels, job.Labels);
        Received?.Invoke(job);
    }

    private static int CountLabels(string text)
    {
        var labels = 0;
        foreach (var format in text.Split("^XZ")[..^1])
        {
            var quantity = Quantity().Match(format);
            labels += quantity.Success && int.TryParse(quantity.Groups[1].ValueSpan, out var count) ? count : 1;
        }
        return labels;
    }

    private static int Bit(bool value) => value ? 1 : 0;

    [GeneratedRegex(@"\^PQ(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex Quantity();
}
