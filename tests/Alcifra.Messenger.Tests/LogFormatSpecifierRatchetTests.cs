using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Alcifra.Messenger.Tests;

/// <summary>
/// A log template's numeric format specifier must not meet an argument that is not a number (#2763).
/// </summary>
/// <remarks>
/// <para>
/// <b>The bug this guards</b> (AlcifraMobile #490, found on the Pixel walk of the USB security key): a template said
/// <c>"… endpoints {In:X2}/{Out:X2}"</c> and the arguments were Android's <c>UsbAddressing</c> <b>enum</b>. The
/// formatting runs when the call EXECUTES, and an enum refuses <c>X2</c> — so the logging provider threw
/// <c>ArgumentException</c> inside the logger, on the caller's thread, aborting the operation the line was meant to
/// explain. It read as a USB hang for several walk rounds.
/// </para>
/// <para>
/// <b>What can be checked without a compiler.</b> This is a source scan: a numeric specifier is allowed only where
/// the argument's TEXT proves a number — a numeric literal, a numeric cast, or a quantity by name. Every other site
/// is listed in <c>tools/log-format-specifiers.tsv</c> with its reason; like every ratchet here the inventory only
/// falls. The decision for the failure mode is <b>cast at the call</b> — <c>(int)incoming.Address</c>.
/// </para>
/// </remarks>
public sealed class LogFormatSpecifierRatchetTests
{
    private static readonly Regex LogCall = new(
        @"\b(?:Log(?:Trace|Debug|Information|Warning|Error|Critical)|\w*Log\s*\.\s*(?:Trace|Debug|Information|Warning|Error|Critical|Info|Warn|Fatal))\s*\(",
        RegexOptions.Compiled);

    // EVERY placeholder, specifier or not — an earlier {Name} still consumes an argument, so filtering to the numeric
    // ones first would shift every ordinal after it onto the wrong argument. {Name,8:F0} keeps alignment out of the spec.
    private static readonly Regex Placeholder = new(@"\{(?<arg>[^:{}]+?)(?:\s*:\s*(?<spec>[^}]+))?\}", RegexOptions.Compiled);

    private static readonly Regex NumericSpecifier = new(@"^[XxBbNnFfDdGg]\d*$", RegexOptions.Compiled);

    private static readonly Regex NumericEvidence = new(
        @"\(\s*(?:u?int|u?long|u?short|u?byte|sbyte|double|float|decimal)\s*\)"
        + @"|^\s*-?\d[\d_]*(?:\.\d+)?[fFdDmM]?\s*$"
        + @"|\b(?:Count|Length)\b"
        + @"|\b(?:Total|Elapsed|Remaining)\w*\b"
        + @"|\b\w+(?:Milliseconds|Seconds|Minutes|Hours|Days|Ticks|Bytes|Kb|Mb|Gb)\b"
        + @"|\b\w*(?:Count|Length|Size|Id|Height|Width|Extent)\b",
        RegexOptions.Compiled);

    [Fact]
    public void A_numeric_specifier_meets_only_an_argument_that_proves_a_number()
    {
        if (RepositoryRoot() is not { } root)
        {
            return;   // not a source checkout (a packaged test run): nothing to scan
        }

        var inventory = Inventory(root);
        var sites = ObservedSites(root);
        var added = sites.Keys.Where(site => !inventory.ContainsKey(site))
            .Select(site => $"{site}\t{sites[site]}\t# <why this is numeric — or cast at the call>")
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(added.Count == 0,
            "A log template gives a numeric format specifier to an argument that does not prove a number (#2763). "
            + "An ENUM there makes the logging provider throw inside the logger and aborts the caller. Cast at the "
            + "call — (int)endpoint.Address — or record the site with its reason in tools/log-format-specifiers.tsv:"
            + Environment.NewLine + string.Join(Environment.NewLine, added));

        // The inventory may only shrink: an entry whose site no longer exists is deleted, never left to rot.
        var stale = inventory.Keys.Where(site => !sites.ContainsKey(site)).Order(StringComparer.Ordinal).ToList();
        Assert.True(stale.Count == 0,
            "tools/log-format-specifiers.tsv lists sites that no longer carry a numeric specifier — delete them:"
            + Environment.NewLine + string.Join(Environment.NewLine, stale));
    }

    private static Dictionary<string, string> ObservedSites(string root)
    {
        var sites = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            foreach (Match call in LogCall.Matches(text))
            {
                var window = text.Substring(call.Index, Math.Min(600, text.Length - call.Index));
                var end = window.IndexOf(");", StringComparison.Ordinal);
                var arguments = end > 0 ? window[..end] : window;
                // EVERY placeholder, specifier or not: an earlier {Name} still consumes an argument, so filtering to
                // the numeric ones first would shift every ordinal after it onto the wrong argument.
                var placeholders = Placeholder.Matches(arguments).ToList();
                var names = Arguments(arguments);   // names[0] is the template literal itself
                for (var ordinal = 0; ordinal < placeholders.Count; ordinal++)
                {
                    if (!placeholders[ordinal].Groups["spec"].Success)
                    {
                        continue;
                    }

                    var specifier = placeholders[ordinal].Groups["spec"].Value.Trim();
                    if (!NumericSpecifier.IsMatch(specifier))
                    {
                        continue;
                    }

                    var argument = ordinal + 1 < names.Count ? names[ordinal + 1] : string.Empty;
                    if (!NumericEvidence.IsMatch(argument))
                    {
                        var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                        var line = text.AsSpan(0, call.Index).Count('\n') + 1;
                        sites[$"{relative}:{line}"] = $"{placeholders[ordinal].Value} on '{argument}'";
                    }
                }
            }
        }

        return sites;
    }

    // A rough argument list for one call: split on commas outside parentheses and string literals. The call's own
    // opening parenthesis is skipped first — counting it left the depth at one, so no comma ever split.
    private static List<string> Arguments(string arguments)
    {
        var list = new List<string>();
        var open = arguments.IndexOf('(');
        if (open >= 0)
        {
            arguments = arguments[(open + 1)..];
        }

        var depth = 0;
        var inString = false;
        var current = new System.Text.StringBuilder();
        for (var i = 0; i < arguments.Length; i++)
        {
            var c = arguments[i];
            if (c == '"' && (i == 0 || arguments[i - 1] != '\\'))
            {
                inString = !inString;
            }

            if (!inString)
            {
                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                }
                else if (c == ',' && depth == 0)
                {
                    list.Add(current.ToString().Trim());
                    current.Clear();
                    continue;
                }
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            list.Add(current.ToString().Trim());
        }

        return list;
    }

    private static Dictionary<string, string> Inventory(string root)
    {
        var path = Path.Combine(root, "tools", "log-format-specifiers.tsv");
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            return entries;
        }

        foreach (var line in File.ReadAllLines(path))
        {
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var site = line.Split('\t', 2)[0];
            entries[site] = line;
        }

        return entries;
    }

    private static string? RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AlcifraMessenger.slnx")))
            {
                return directory.FullName;
            }
        }

        return null;
    }
}
