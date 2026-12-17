using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace Alcifra.Messenger.Tests;

// The 1000-line rule (CLAUDE.md) enforced rather than stated, ported from AlcifraPrivate's
// OverLimitFileCeilingTests (core ADRs 0572/0732). Every authored file under src/, tests/ and tools/ must be
// under 1000 lines unless it has an entry in Ceilings — the override list is standing DEBT, not a licence:
// an entry pins its measured size and fails on growth, and a file that passes under 1000 deletes its entry
// (the general rule catches it if it crosses back).
//
// Generated output is excluded by what produced it: EF migrations and their Designer/snapshot files, and
// *.g.cs.
public class OverLimitFileCeilingTests
{
    // File → its ceiling, measured when the guard was added (or last lowered). Growth fails; a deliberate
    // tranche lowers the number in the same commit. When a file passes under 1000, delete its entry.
    private static readonly Dictionary<string, int> Ceilings = new()
    {
    };

    // Over the limit and measured by a DIFFERENT, richer guard: not exceptions, the opposite. Listing such a
    // file here as well would put two guards on one file, which will eventually disagree.
    private static readonly Dictionary<string, string> GuardedElsewhere = new()
    {
    };

    // The trees whose files are AUTHORED. Generated output is excluded below rather than here, because the
    // exclusions are about what produced a file, not where it lives.
    private static readonly string[] AuthoredTrees = ["src", "tests", "tools"];

    [Fact]
    public void Every_authored_file_over_the_limit_has_an_entry()
    {
        var root = Root();
        var unlisted = new List<string>();

        foreach (var tree in AuthoredTrees)
        {
            var treePath = Path.Combine(root, tree);
            if (!Directory.Exists(treePath))
            {
                continue;
            }

            foreach (var path in Directory.EnumerateFiles(treePath, "*", SearchOption.AllDirectories))
            {
                var ext = Path.GetExtension(path);
                if (ext is not (".cs" or ".razor" or ".axaml"))
                {
                    continue;
                }

                var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (rel.Contains("/obj/", StringComparison.Ordinal)
                    || rel.Contains("/bin/", StringComparison.Ordinal)
                    || rel.Contains("/Migrations/", StringComparison.Ordinal)
                    || rel.EndsWith(".Designer.cs", StringComparison.Ordinal)
                    || rel.EndsWith(".g.cs", StringComparison.Ordinal))
                {
                    continue;
                }

                var lines = File.ReadAllLines(path).Length;
                if (lines >= 1000 && !Ceilings.ContainsKey(rel) && !GuardedElsewhere.ContainsKey(rel))
                {
                    unlisted.Add($"{rel} ({lines} lines)");
                }
            }
        }

        Assert.True(unlisted.Count == 0,
            "These authored files are at or over the 1000-line limit with no entry in Ceilings:\n  "
            + string.Join("\n  ", unlisted.OrderBy(f => f, StringComparer.Ordinal))
            + "\n\nCLAUDE.md's standing principle is that no hand-written class exceeds 1000 lines and that an "
            + "exception is NOT yours to grant. Split the file by responsibility — or, with the owner's explicit "
            + "confirmation, add it to Ceilings at its measured size in this same commit, with the reason.");
    }

    [Fact]
    public void Over_limit_files_do_not_grow()
    {
        var root = Root();
        foreach (var (file, ceiling) in Ceilings)
        {
            var tree = file.Split('/')[0];
            if (!Directory.Exists(Path.Combine(root, tree)))
            {
                // A tree withheld from a public mirror has nothing to measure. Skipping a MISSING TREE is not
                // the same as skipping a missing file: the file below still has to exist.
                continue;
            }

            var path = Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), $"{file} not found — if it moved or was deleted, update its Ceilings entry.");

            var lines = File.ReadAllLines(path).Length;
            Assert.True(lines <= ceiling,
                $"{file} is {lines} lines, over its {ceiling}-line ceiling by {lines - ceiling}.\n"
                + "This file is on the 1000-line standing-debt list, so it may only get smaller. Put "
                + "the new code in a class that owns the responsibility — or, if it genuinely belongs here, raise "
                + "the ceiling deliberately in this same commit and say why in its message.");

            // A ceiling more than a tranche (150 lines) above reality is a stale ceiling asserting nothing —
            // bank the shrink by lowering the entry.
            Assert.True(ceiling - lines <= 150,
                $"{file} is {lines} lines but its ceiling is {ceiling} — the slack ({ceiling - lines}) exceeds a "
                + "tranche. Lower the Ceilings entry to the measured size so the next regression is caught.");
        }
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && Directory.GetFiles(dir.FullName, "*.slnx").Length == 0)
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException(
            $"Could not locate the repository root (the directory holding a .slnx) from {AppContext.BaseDirectory}.");
    }
}
