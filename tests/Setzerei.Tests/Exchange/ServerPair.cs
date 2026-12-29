// SPDX-License-Identifier: MIT
using System.Net.Security;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Exchange;

/// <summary>Zwei vollständige Server: Der zweite holt vom ersten, ohne Netz dazwischen.</summary>
internal sealed class ServerPair : IAsyncDisposable
{
    public const string Url = "https://quelle.example";

    private readonly Action<IServiceCollection>? _services;

    private ServerPair(SetzereiFixture source, Wire wire, Action<IServiceCollection>? services) => (Source, Line, _services) = (source, wire, services);

    public SetzereiFixture Source { get; }

    public SetzereiFixture Target { get; private set; } = null!;

    /// <summary>Verbindung zwischen beiden.</summary>
    public Wire Line { get; }

    public string Key { get; private set; } = "";

    public PartnerItem Partner { get; private set; } = null!;

    public SyncService Runs => Target.Get<SyncService>();

    public SourceService Sources => Target.Get<SourceService>();

    public static async Task<ServerPair> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite, SetzereiFixture? source = null, Action<IServiceCollection>? services = null, ShiftedTime? time = null)
    {
        source ??= await SetzereiFixture.StartAsync(kind);
        var pair = new ServerPair(source, new Wire(source), services);
        pair.Target = await SetzereiFixture.StartAsync(kind, null, pair.Register, time);
        var created = await source.Get<PartnerService>().CreateAsync(source.System, new PartnerInput
        {
            Name = "Werk Süd", Parts = new ExchangeParts { WebApps = true, Automations = true, Variables = true, Connections = true },
        });
        (pair.Key, pair.Partner) = (created.Key, created.Partner);
        return pair;
    }

    public Task RestartTargetAsync() => Target.RestartAsync(null, Register);

    public Task<SourceItem> AddSourceAsync(SyncDefinition? definition = null, string? name = "Entwicklung") =>
        Sources.CreateAsync(Target.System, new SourceInput { Name = name, Url = Url, Key = Key, Definition = definition ?? new SyncDefinition() });

    /// <summary>Vergleicht und wartet auf die Vorschau.</summary>
    public async Task<SyncRunItem> PreviewAsync(SourceItem source, SyncRunState expected = SyncRunState.Ready)
    {
        var run = await Runs.PreviewAsync(Target.System, source.Id);
        return await WaitAsync(run.Id, expected);
    }

    /// <summary>Vergleicht, entscheidet und übernimmt.</summary>
    public async Task<SyncRunItem> SyncAsync(SourceItem source, SyncRunState expected = SyncRunState.Done, SyncDecision? decide = null)
    {
        var run = await PreviewAsync(source);
        if (decide is { } decision) await Runs.DecideAsync(Target.System, run.Id, [.. (await EntriesAsync(run)).Where(e => e.Conflict is not null).Select(e => new SyncDecisionInput(e.Id, decision))]);
        await Runs.StartAsync(Target.System, run.Id);
        return await WaitAsync(run.Id, expected);
    }

    public async Task<IReadOnlyList<SyncEntry>> EntriesAsync(SyncRunItem run) => (await Runs.EntriesAsync(Target.System, run.Id, new ListQuery { Limit = 200 })).Items;

    public async Task<SyncRunItem> WaitAsync(string runId, SyncRunState expected)
    {
        for (var i = 0; i < 1500; i++)
        {
            var run = await Runs.GetAsync(Target.System, runId);
            if (run.State == expected) return run;
            if (run.State is not (SyncRunState.Planning or SyncRunState.Running))
            {
                var details = string.Join("; ", (await EntriesAsync(run)).Where(e => e.Error is not null || e.State == SyncItemState.Waiting).Select(e => $"{e.Path}: {e.State} {e.Conflict} {e.Error?.Key} {SetzereiJson.Write(e.Error?.Args)}"));
                Assert.Fail($"Lauf ist {run.State} statt {expected}: {run.Error?.Key} {SetzereiJson.Write(run.Error?.Args)} {details}");
            }
            await Task.Delay(20);
        }
        throw new TimeoutException($"Lauf wurde nicht {expected}.");
    }

    /// <summary>Datei am Ziel nach ihrem Pfad.</summary>
    public async Task<FileDetail?> FindAsync(string path)
    {
        var id = await IdAsync(path);
        return id is null ? null : await Target.Files().GetAsync(Target.System, id);
    }

    public async Task<FileDetail> FileAsync(string path) => await FindAsync(path) ?? throw new InvalidOperationException($"„{path}“ fehlt am Ziel.");

    public async Task<byte[]> ContentAsync(string path) => (await Target.Files().ContentAsync(Target.System, (await FileAsync(path)).Id, null)).Bytes;

    public async ValueTask DisposeAsync()
    {
        if (Target is not null) await Target.DisposeAsync();
        await Source.DisposeAsync();
    }

    private async Task<string?> IdAsync(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        foreach (var id in await Target.Db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM library_files WHERE name_key = @key AND trash_id IS NULL", new { key = NameKey.Of(name) })))
        {
            if ((await Target.Files().GetAsync(Target.System, id)).Path == path) return id;
        }
        return null;
    }

    private void Register(IServiceCollection services)
    {
        services.AddSingleton<FeedTransport>(Line);
        services.AddSingleton(new ExchangeTimes { Poll = TimeSpan.FromMilliseconds(100), Retries = [TimeSpan.FromMilliseconds(20)] });
        _services?.Invoke(services);
    }

    /// <summary>Leitung, die sich stören lässt.</summary>
    internal sealed class Wire(SetzereiFixture source) : FeedTransport
    {
        /// <summary>Ersetzt eine Antwort; <c>null</c> lässt sie durch.</summary>
        public Func<HttpRequestMessage, HttpResponseMessage?>? Disturb { get; set; }

        /// <summary>Ändert den Inhalt einer Antwort.</summary>
        public Func<string, byte[], byte[]>? Change { get; set; }

        /// <summary>Geholte Wege.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; } = new();

        public override HttpMessageHandler Open(RemoteCertificateValidationCallback validate) => new Handler(this, source);

        private sealed class Handler(Wire wire, SetzereiFixture source) : DelegatingHandler(source.App.GetTestServer().CreateHandler())
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                request.Headers.Host = "localhost"; // unter diesem Namen kennt sich der Server der Tests
                wire.Requests.Enqueue(path);
                if (wire.Disturb?.Invoke(request) is { } answer) return answer;
                var response = await base.SendAsync(request, cancellationToken);
                if (wire.Change is { } change) response.Content = new ByteArrayContent(change(path, await response.Content.ReadAsByteArrayAsync(cancellationToken))) { Headers = { ContentType = response.Content.Headers.ContentType } };
                return response;
            }
        }
    }
}
