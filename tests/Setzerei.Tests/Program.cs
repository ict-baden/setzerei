// SPDX-License-Identifier: MIT
using System.Globalization;
using Setzerei.Core.Data;
using Setzerei.Tests.Automation;
using Setzerei.Tests.Printing;

namespace Setzerei.Tests;

/// <summary>
/// Misst den Durchsatz der Druckannahme und des Sendens (<see cref="Throughput"/>):
/// <c>dotnet Setzerei.Tests.dll --measure --jobs 20000 --printers 20 --callers 32 [--postgres]</c>, mit <c>--automations 8</c> statt
/// der Druck-API die Automatiken (<see cref="AutomationThroughput"/>). Der Testlauf benutzt es nicht.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (!args.Contains("--measure"))
        {
            Console.Error.WriteLine("Aufruf: dotnet Setzerei.Tests.dll --measure [--jobs n] [--printers n] [--callers n] [--automations n] [--postgres]");
            return 2;
        }
        var kind = args.Contains("--postgres") ? DatabaseKind.PostgreSql : DatabaseKind.Sqlite;
        if (Number("--automations", 0) is > 0 and var automations)
        {
            await AutomationThroughput.RunAsync(kind, Number("--jobs", 5000), automations, Number("--callers", 32));
            return 0;
        }
        await Throughput.RunAsync(kind, Number("--jobs", 5000), Number("--printers", 20), Number("--callers", 32));
        return 0;

        int Number(string name, int otherwise) =>
            Array.IndexOf(args, name) is >= 0 and var at && at + 1 < args.Length ? int.Parse(args[at + 1], CultureInfo.InvariantCulture) : otherwise;
    }
}
