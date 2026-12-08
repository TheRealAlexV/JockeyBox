using System;
using System.IO;
using System.Reflection;
using JockeyBox.Tools;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// <see cref="Log.ReadLines"/> must read the file <see cref="Log.Open"/> opened, not
/// one re-derived from the live <c>JOCKEYBOX_HOME</c>. The startup path holds the
/// writer for the life of the process, and anything that later moves the home
/// (the <c>--selftest</c> dock-page probe does exactly that) would otherwise make a
/// diagnostic print a log nobody wrote to - the silence this log exists to end.
/// </summary>
[Collection(nameof(JockeyBoxHomeCollection))]
public sealed class LogReadLinesTests
{
    /// <summary>
    /// <see cref="Log"/> keeps its writer in a private static and offers no close,
    /// so the test puts the field back exactly as it found it: the real startup
    /// writer (if <see cref="StartupEvidenceTests"/> already opened one) stays open
    /// and usable, and the throwaway writer on the temp home is disposed.
    /// </summary>
    private static readonly FieldInfo WriterField =
        typeof(Log).GetField("_writer", BindingFlags.NonPublic | BindingFlags.Static)!;

    [Fact]
    public void ReadLines_ReadsTheFileTheWriterHolds_NotTheCurrentHome()
    {
        string? previousHome = Environment.GetEnvironmentVariable(AppPaths.HomeVariable);
        object? previousWriter = WriterField.GetValue(null);
        string homeA = NewTempHome();
        string homeB = NewTempHome();

        try
        {
            Environment.SetEnvironmentVariable(AppPaths.HomeVariable, homeA);
            WriterField.SetValue(null, null);   // force Open() to take a writer on A

            Log.Open();
            const string written = "line written to the home the writer holds";
            Log.Info(written);

            // An unrelated log that re-deriving the path from the live home would find.
            Environment.SetEnvironmentVariable(AppPaths.HomeVariable, homeB);
            Directory.CreateDirectory(Path.Combine(homeB, "logs"));
            const string unrelated = "line from the home the writer is NOT holding";
            File.WriteAllText(Log.FilePath, unrelated + Environment.NewLine);

            string[] lines = Log.ReadLines();

            Assert.Contains(lines, line => line.Contains(written, StringComparison.Ordinal));
            Assert.DoesNotContain(lines, line => line.Contains(unrelated, StringComparison.Ordinal));
        }
        finally
        {
            (WriterField.GetValue(null) as IDisposable)?.Dispose();
            WriterField.SetValue(null, previousWriter);
            Environment.SetEnvironmentVariable(AppPaths.HomeVariable, previousHome);
            TryDelete(homeA);
            TryDelete(homeB);
        }
    }

    private static string NewTempHome()
    {
        string path = Path.Combine(
            Path.GetTempPath(), "jb-log-readlines-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { /* best-effort cleanup */ }
    }
}
