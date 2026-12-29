// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Devices;
using Plakette.Core.Platform;
using Setzerei.Core.Demo;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;

namespace Setzerei.Tests.Printing;

/// <summary>Wege zum Drucker.</summary>
public sealed class TransportTests
{
    private static readonly byte[] Label = Encoding.UTF8.GetBytes("^XA^FO10,10^FDÄpfel^FS^XZ");

    [Fact]
    public async Task Lpr_follows_rfc_1179()
    {
        await using var print = await PrintServer.StartAsync();
        await using var spooler = new LprServer();
        var printer = print.Stubs.Printers.Add("Halle", $"127.0.0.1:{spooler.Port}/etiketten", PrinterConnection.Lpr);
        var job = await print.Service.SubmitRawAsync(print.System, new RawPrintRequest { Printer = printer.Id, Data = Label, JobName = "Äpfel & Birnen", Source = PrintSource.Api });
        await print.UntilAsync(job.Id, PrintJobState.Sent);
        var received = Assert.Single(spooler.Jobs);
        Assert.Equal("etiketten", received.Queue);
        Assert.Equal(Label, received.Data);
        var lines = received.Control.TrimEnd('\n').Split('\n');
        Assert.Matches("^H.+$", lines[0]);
        Assert.StartsWith("P", lines[1], StringComparison.Ordinal);
        Assert.Contains("J_pfel_&_Birnen", lines);
        Assert.Contains(lines, l => l.StartsWith("ldfA", StringComparison.Ordinal)); // l = unverändert
        Assert.Matches(@"^cfA\d{3}.+$", received.ControlName);
        Assert.Equal("d" + received.ControlName[1..], received.DataName);
    }

    [Fact]
    public async Task Lpr_that_is_refused_before_the_data_is_tried_again()
    {
        await using var print = await PrintServer.StartAsync();
        await using var spooler = new LprServer { RefuseQueue = true };
        var printer = print.Stubs.Printers.Add("Halle", $"127.0.0.1:{spooler.Port}/voll", PrinterConnection.Lpr);
        var job = await print.Service.SubmitRawAsync(print.System, new RawPrintRequest { Printer = printer.Id, Data = Label, Source = PrintSource.Api });
        Assert.Equal(PrintingErrors.QueueRefused.Code, (await print.UntilAsync(job.Id, PrintJobState.Waiting)).Error!.Code);
        spooler.RefuseQueue = false;
        await print.UntilAsync(job.Id, PrintJobState.Sent);
        Assert.Single(spooler.Jobs);
    }

    [Fact]
    public async Task Lpr_without_acknowledgement_of_the_data_is_unclear()
    {
        await using var print = await PrintServer.StartAsync();
        await using var spooler = new LprServer { DropAfterData = true };
        var printer = print.Stubs.Printers.Add("Halle", $"127.0.0.1:{spooler.Port}/lp", PrinterConnection.Lpr);
        var job = await print.Service.SubmitRawAsync(print.System, new RawPrintRequest { Printer = printer.Id, Data = Label, Source = PrintSource.Api });
        await print.UntilAsync(job.Id, PrintJobState.Unclear);
    }

    [Theory]
    [InlineData("10.0.0.5", "10.0.0.5", 515, "lp")]
    [InlineData("10.0.0.5/raw", "10.0.0.5", 515, "raw")]
    [InlineData("drucker.halle:1515/q1", "drucker.halle", 1515, "q1")]
    [InlineData("[fe80::1]:515/q", "fe80::1", 515, "q")]
    [InlineData("[fe80::1]/q", "fe80::1", 515, "q")]
    public void Lpr_addresses_are_understood(string address, string host, int port, string queue) => Assert.Equal((host, port, queue), LprPrintTransport.ParseAddress(address));

    [Theory]
    [InlineData("10.0.0.5/")]
    [InlineData("10.0.0.5/a b")]
    [InlineData("10.0.0.5/a\nb")]
    [InlineData("/q")]
    public void Lpr_addresses_that_would_break_the_protocol_are_refused(string address) => Assert.Null(LprPrintTransport.ParseAddress(address));

    [Fact]
    public async Task Tls_trusts_only_the_stored_certificate()
    {
        await using var print = await PrintServer.StartAsync();
        await using var device = new TlsPrinter();
        var printer = print.Stubs.Printers.Add("Sicher", $"127.0.0.1:{device.Port}", PrinterConnection.Tls);
        print.Stubs.Printers.Change(printer.Id, p => p with { CertificateSha256 = new string('0', 64) });
        var job = await print.Service.SubmitRawAsync(print.System, new RawPrintRequest { Printer = printer.Id, Data = Label, Source = PrintSource.Api });
        var waiting = await print.UntilAsync(job.Id, PrintJobState.Waiting);
        Assert.Equal(PrintingErrors.CertificateMismatch.Code, waiting.Error!.Code);
        Assert.Equal(device.Fingerprint, TlsTransport.NormalizeFingerprint(waiting.Error.Args!["found"]!.ToString()!));
        Assert.Empty(device.Jobs);
        print.Stubs.Printers.Change(printer.Id, p => p with { CertificateSha256 = device.Fingerprint });
        await print.UntilAsync(job.Id, PrintJobState.Sent);
        Assert.Equal(Label, Assert.Single(device.Jobs));
    }

    [Fact]
    public async Task Files_stay_in_the_data_folder()
    {
        await using var print = await PrintServer.StartAsync();
        var printer = print.Stubs.Printers.Add("Datei", "probe", PrinterConnection.File);
        var job = await print.Service.SubmitRawAsync(print.System, new RawPrintRequest { Printer = printer.Id, Data = Label, Source = PrintSource.Api });
        await print.UntilAsync(job.Id, PrintJobState.Sent);
        Assert.Equal(Label, await File.ReadAllBytesAsync(Path.Combine(print.Server.Options.DataFolder, FilePrintTransport.FolderName, "probe", job.Id + ".prn")));

        var outside = print.Stubs.Printers.Add("Draußen", "../../boese", PrinterConnection.File);
        var refused = await print.Service.SubmitRawAsync(print.System, new RawPrintRequest { Printer = outside.Id, Data = Label, Source = PrintSource.Api });
        Assert.Equal(PrintingErrors.AddressInvalid.Code, (await print.UntilAsync(refused.Id, PrintJobState.Waiting, PrintJobState.Failed)).Error!.Code);
    }

    [Fact]
    public async Task Files_are_only_written_in_the_demo()
    {
        await using var print = await PrintServer.StartAsync(services: s => s.AddSingleton(new PrintingOptions()));
        var printer = print.Stubs.Printers.Add("Datei", "probe", PrinterConnection.File);
        var job = await print.Service.SubmitRawAsync(print.System, new RawPrintRequest { Printer = printer.Id, Data = Label, Source = PrintSource.Api });
        Assert.Equal(PrintingErrors.ConnectionUnsupported.Code, (await print.UntilAsync(job.Id, PrintJobState.Waiting, PrintJobState.Failed)).Error!.Code);
    }

    [Fact]
    public async Task Queues_of_the_system_get_the_data_unchanged()
    {
        var queues = new SystemQueues();
        await using var print = await PrintServer.StartAsync(services: s => s.AddSingleton<Func<IPrinterProvider>>(() => queues));
        var printer = print.Stubs.Printers.Add("CUPS", "halle-1", PrinterConnection.System);
        queues.Failures = 1;
        var job = await print.Service.SubmitRawAsync(print.System, new RawPrintRequest { Printer = printer.Id, Data = Label, JobName = "Kiste", Source = PrintSource.Api });
        await print.UntilAsync(job.Id, PrintJobState.Sent);
        var sent = Assert.Single(queues.Sent);
        Assert.Equal(("halle-1", "Kiste"), (sent.Queue, sent.Name));
        Assert.Equal(Label, sent.Data);
        Assert.Contains("postponed", await print.HistoryAsync(job.Id));
    }

    /// <summary>Hatte das System schon Daten, wird nie von selbst noch einmal gesendet; ein unerwarteter Fehler zählt genauso.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_queue_that_fails_after_the_first_byte_ends_as_unclear(bool stated)
    {
        var queues = new SystemQueues { Failures = 1, Failure = stated ? new Plakette.Core.Printing.TransportException("abgebrochen", Plakette.Core.Printing.SendState.Unclear) : new InvalidOperationException("unerwartet") };
        await using var print = await PrintServer.StartAsync(services: s => s.AddSingleton<Func<IPrinterProvider>>(() => queues));
        var printer = print.Stubs.Printers.Add("CUPS", "halle-1", PrinterConnection.System);
        var job = await print.Service.SubmitRawAsync(print.System, new RawPrintRequest { Printer = printer.Id, Data = Label, JobName = "Kiste", Source = PrintSource.Api });
        await print.UntilAsync(job.Id, PrintJobState.Unclear);
        Assert.Empty(queues.Sent);
    }

    [Fact]
    public async Task A_device_that_stops_reading_ends_as_unclear()
    {
        await using var print = await PrintServer.StartAsync(times: PrintServer.FastTimes with { Progress = TimeSpan.FromMilliseconds(400) });
        print.Device.Mode = SimulatorMode.Hang;
        var job = await print.Service.SubmitRawAsync(print.System, new RawPrintRequest { Printer = print.Printer.Id, Data = new byte[20_000_000], Source = PrintSource.Api });
        var unclear = await print.UntilAsync(job.Id, PrintJobState.Unclear);
        Assert.Equal(PrintingErrors.Interrupted.Code, unclear.Error!.Code);
    }

    /// <summary>Warteschlangen des Betriebssystems im Speicher.</summary>
    private sealed class SystemQueues : IPrinterProvider
    {
        public List<(string Queue, byte[] Data, string Name)> Sent { get; } = [];

        public int Failures { get; set; }

        public Exception Failure { get; init; } = new IOException("lp: Dienst nicht erreichbar");

        public bool IsSupported => true;

        public string? UnsupportedReason => null;

        public string? DefaultPrinterName => null;

        public IReadOnlyList<SystemPrinter> List() => [];

        public Task SendRawAsync(string queueName, byte[] data, string jobName, CancellationToken ct)
        {
            if (Failures-- > 0) throw Failure;
            Sent.Add((queueName, data, jobName));
            return Task.CompletedTask;
        }
    }

    private sealed record LprJob(string Queue, string ControlName, string Control, string DataName, byte[] Data);

    /// <summary>Kleiner Empfänger nach RFC 1179, der streng auf die Reihenfolge achtet.</summary>
    private sealed class LprServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly List<LprJob> _jobs = [];

        public LprServer()
        {
            _listener.Start();
            _loop = Task.Run(AcceptAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public volatile bool RefuseQueue;

        public bool DropAfterData { get; init; }

        public IReadOnlyList<LprJob> Jobs
        {
            get
            {
                lock (_jobs) return [.. _jobs];
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    await ServeAsync(client.GetStream());
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or InvalidOperationException)
                {
                    // Gegenstelle weg oder Ende des Tests.
                }
            }
        }

        private async Task ServeAsync(NetworkStream stream)
        {
            var command = await LineAsync(stream);
            Assert.Equal('\x02', command[0]);
            stream.WriteByte(RefuseQueue ? (byte)1 : (byte)0);
            if (RefuseQueue) return;
            var (controlName, control) = await FileAsync(stream, '\x02', true);
            var (dataName, data) = await FileAsync(stream, '\x03', !DropAfterData);
            if (DropAfterData) return;
            lock (_jobs) _jobs.Add(new LprJob(command[1..], controlName, Encoding.ASCII.GetString(control), dataName, data));
        }

        private static async Task<(string Name, byte[] Data)> FileAsync(NetworkStream stream, char kind, bool acknowledge)
        {
            var line = await LineAsync(stream);
            Assert.Equal(kind, line[0]);
            var parts = line[1..].Split(' ');
            stream.WriteByte(0);
            var data = new byte[int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture)];
            await stream.ReadExactlyAsync(data);
            Assert.Equal(0, stream.ReadByte());
            if (acknowledge) stream.WriteByte(0);
            return (parts[1], data);
        }

        private static async Task<string> LineAsync(NetworkStream stream)
        {
            var line = new StringBuilder();
            var one = new byte[1];
            while (await stream.ReadAsync(one) == 1 && one[0] != '\n') line.Append((char)one[0]);
            return line.Length == 0 ? throw new IOException("leer") : line.ToString();
        }
    }

    /// <summary>Drucker mit selbst ausgestelltem Zertifikat.</summary>
    private sealed class TlsPrinter : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly X509Certificate2 _certificate;
        private readonly Task _loop;
        private readonly List<byte[]> _jobs = [];

        public TlsPrinter()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=drucker", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            _certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
            _listener.Start();
            _loop = Task.Run(AcceptAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public string Fingerprint => TlsTransport.NormalizeFingerprint(TlsTransport.Fingerprint(_certificate))!;

        public IReadOnlyList<byte[]> Jobs
        {
            get
            {
                lock (_jobs) return [.. _jobs];
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _certificate.Dispose();
            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    await using var stream = new SslStream(client.GetStream());
                    await stream.AuthenticateAsServerAsync(_certificate);
                    using var data = new MemoryStream();
                    await stream.CopyToAsync(data, _stop.Token);
                    if (data.Length == 0) continue;
                    lock (_jobs) _jobs.Add(data.ToArray());
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or InvalidOperationException or System.Security.Authentication.AuthenticationException)
                {
                    // Gegenstelle lehnt ab oder Ende des Tests.
                }
            }
        }
    }
}
