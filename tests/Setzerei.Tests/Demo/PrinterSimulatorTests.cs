// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Sockets;
using System.Text;
using Setzerei.Core.Demo;

namespace Setzerei.Tests.Demo;

/// <summary>Der simulierte Drucker muss sich wie ein echter benehmen, sonst taugen die Tests der Warteschlangen nichts.</summary>
public sealed class PrinterSimulatorTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Jobs_arrive_complete_and_labels_are_counted()
    {
        await using var printer = PrinterSimulator.Start();
        await SendAsync(printer, "^XA^FDeins^FS^XZ\n^XA^FDzwei^FS^PQ5^XZ");
        await SendAsync(printer, "^XA^XZ");
        var jobs = await printer.WaitForJobsAsync(2, Limit);
        Assert.Equal([6, 1], jobs.Select(j => j.Labels));
        Assert.All(jobs, j => Assert.True(j.Complete));
        Assert.Equal((7, 1), (printer.Labels, printer.MostConnections));
        printer.Clear();
        Assert.Empty(printer.Jobs);
        await Assert.ThrowsAsync<TimeoutException>(() => printer.WaitForJobsAsync(1, TimeSpan.FromMilliseconds(50)));
    }

    [Fact]
    public async Task Status_queries_show_the_state()
    {
        await using var printer = PrinterSimulator.Start();
        Assert.StartsWith("\u0002030,0,0,", await AskAsync(printer, "~HS"));
        printer.PaperOut = printer.HeadOpen = printer.Paused = true;
        var lines = (await AskAsync(printer, "~HS")).Split("\r\n");
        Assert.StartsWith("\u0002030,1,1,", lines[0]);
        Assert.StartsWith("\u0002001,0,1,0,", lines[1]);
        Assert.Contains("00000005", await AskAsync(printer, "~HQES\r\n"));
        Assert.Empty(printer.Jobs); // Abfragen sind keine Aufträge
        printer.AnswersStatus = false;
        Assert.Equal("", await AskAsync(printer, "~HS"));
    }

    /// <summary>Ein Puffer für alle Verbindungen: Halbe Formate bleiben stehen und verschmelzen, <c>~JA</c> und Ausschalten leeren ihn.</summary>
    [Fact]
    public async Task The_buffer_belongs_to_the_device()
    {
        await using var printer = PrinterSimulator.Start();
        printer.PaperOut = true;
        await SendAsync(printer, "^XA^FDeins^FS^XZ^XA^FDzwei^FS^XZ");
        Assert.StartsWith("\u0002030,1,0,1245,002,0,0,0,", await AskAsync(printer, "~HS"));
        printer.PaperOut = false;
        Assert.Equal(["^XA^FDeins^FS^XZ", "^XA^FDzwei^FS^XZ"], printer.Printed);
        await SendAsync(printer, "^XA^FDhalb");
        Assert.StartsWith("\u0002030,0,0,1245,000,0,0,1,", await AskAsync(printer, "~HS"));
        await SendAsync(printer, "^XA^FDdrei^XZ");
        Assert.Equal("^XA^FDhalb^XA^FDdrei^XZ", printer.Printed[^1]);

        printer.Paused = true;
        await SendAsync(printer, "^XA^XZ^XA^FDhalb");
        await SendAsync(printer, "~JA");
        Assert.Equal(0, printer.Buffered);
        await SendAsync(printer, "^XA^XZ");
        Assert.Equal(1, printer.Buffered);
        printer.PowerCycle();
        printer.Paused = false;
        Assert.Equal(3, printer.Printed.Count);
    }

    /// <summary>Wer ablehnt, behält seinen Port: Bekäme ihn der nächste Drucker, hätten zwei dieselbe Adresse, und die Demo startete nicht.</summary>
    [Fact]
    public async Task A_refusing_printer_keeps_its_port()
    {
        var printers = new List<PrinterSimulator>();
        try
        {
            for (var i = 0; i < 100; i++)
            {
                printers.Add(PrinterSimulator.Start());
                printers[^1].Mode = SimulatorMode.Refuse;
            }
            Assert.Equal(printers.Count, printers.Select(p => p.Port).Distinct().Count());
            var error = await Assert.ThrowsAsync<SocketException>(() => SendAsync(printers[0], "x"));
            Assert.Equal(SocketError.ConnectionRefused, error.SocketErrorCode);
            if (OperatingSystem.IsWindows()) // unter Linux dürfte ein anderer ihn ausdrücklich mitbenutzen, von selbst vergeben wird er nicht
            {
                using var other = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                Assert.Throws<SocketException>(() => other.Bind(new IPEndPoint(IPAddress.Loopback, printers[0].Port)));
            }
            printers[0].Mode = SimulatorMode.Normal;
            await SendAsync(printers[0], "^XA^XZ");
            await printers[0].WaitForJobsAsync(1, Limit);
        }
        finally
        {
            foreach (var printer in printers) await printer.DisposeAsync();
        }
    }

    [Fact]
    public async Task Faults_look_like_real_ones()
    {
        await using var printer = PrinterSimulator.Start();
        var port = printer.Port;
        printer.Mode = SimulatorMode.Refuse;
        await Assert.ThrowsAsync<SocketException>(() => SendAsync(printer, "x"));
        printer.Mode = SimulatorMode.Abort;
        Assert.Equal(port, printer.Port);
        printer.AbortAfterBytes = 10;
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var client = await ConnectAsync(printer);
            var stream = client.GetStream();
            for (var i = 0; i < 200; i++)
            {
                await stream.WriteAsync(new byte[4096]);
                await Task.Delay(5);
            }
        });
        var job = Assert.Single(await printer.WaitForJobsAsync(1, Limit));
        Assert.Equal((10, false), (job.Data.Length, job.Complete));

        printer.Mode = SimulatorMode.Hang;
        using (var client = await ConnectAsync(printer))
        {
            await client.GetStream().WriteAsync("~HS"u8.ToArray());
            using var limit = new CancellationTokenSource(200);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetStream().ReadAsync(new byte[10], limit.Token).AsTask());
        }
        printer.Mode = SimulatorMode.Normal;
        await SendAsync(printer, "^XA^XZ");
        await printer.WaitForJobsAsync(2, Limit);
    }

    [Fact]
    public async Task A_simulator_only_listens_on_the_own_machine()
    {
        await using var printer = PrinterSimulator.Start();
        Assert.StartsWith("127.0.0.1:", printer.Address);
        var other = Dns.GetHostAddresses(Dns.GetHostName(), AddressFamily.InterNetwork).FirstOrDefault(a => !IPAddress.IsLoopback(a));
        if (other is null) return;
        using var client = new TcpClient();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<Exception>(() => client.ConnectAsync(other, printer.Port, limit.Token).AsTask());
    }

    private static async Task<TcpClient> ConnectAsync(PrinterSimulator printer)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, printer.Port);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task SendAsync(PrinterSimulator printer, string text)
    {
        using var client = await ConnectAsync(printer);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(text));
        client.Client.Shutdown(SocketShutdown.Send);
        _ = await stream.ReadAsync(new byte[1]);
    }

    private static async Task<string> AskAsync(PrinterSimulator printer, string query)
    {
        using var client = await ConnectAsync(printer);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(query));
        client.Client.Shutdown(SocketShutdown.Send);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        return await reader.ReadToEndAsync();
    }
}
