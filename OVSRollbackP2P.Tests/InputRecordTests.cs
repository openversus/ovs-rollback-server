using System.Diagnostics;
using OVS.Rollback.Core;
using OVS.Rollback.Models;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>The input record (what an engine sent its game) and the comparer that proves several records agree.</summary>
public class InputRecordTests
{
    [Fact]
    public void Each_frame_is_written_once()
    {
        string dir = NewTempDir();
        try
        {
            string path = Path.Combine(dir, "m.0.inputs");
            using (var record = new InputRecord(path, 2))
            {
                record.Sent(Payload(2, slot: 1, startFrame: 5, 0x10, 0x11, 0x12));
                record.Sent(Payload(2, slot: 1, startFrame: 6, 0x11, 0x12, 0x13, 0x14));
            }

            Assert.Equal(
                ["1 5 00000010", "1 6 00000011", "1 7 00000012", "1 8 00000013", "1 9 00000014"],
                File.ReadAllLines(path));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_slot_with_no_frames_writes_nothing()
    {
        string dir = NewTempDir();
        try
        {
            string path = Path.Combine(dir, "m.0.inputs");
            using (var record = new InputRecord(path, 2))
            {
                // Slot 0 has no frames although its start frame is above the mark.
                var payload = Payload(2, slot: 1, startFrame: 3, 0xAB);
                payload.StartFrame[0] = 9;
                record.Sent(payload);
            }

            Assert.Equal(["1 3 000000ab"], File.ReadAllLines(path));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [SkippableFact]
    public void The_comparer_accepts_equal_records()
    {
        Skip.If(!CanRun("python3", "--version"), "python3 is not on PATH");
        string dir = NewTempDir();
        try
        {
            string a = Write(dir, "m.0.inputs", "0 1 00000001", "0 2 00000002", "1 1 0000ffff");
            // A shorter record: only what both hold is compared.
            string b = Write(dir, "m.1.inputs", "0 2 00000002", "1 1 0000FFFF");
            var (exit, output) = Compare(a, b);
            Assert.True(exit == 0, output);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [SkippableFact]
    public void The_comparer_fails_on_one_different_word()
    {
        Skip.If(!CanRun("python3", "--version"), "python3 is not on PATH");
        string dir = NewTempDir();
        try
        {
            string a = Write(dir, "m.0.inputs", "0 1 00000001", "1 7 00000002", "1 8 00000003");
            string b = Write(dir, "m.1.inputs", "0 1 00000001", "1 7 00000004", "1 8 00000003");
            var (exit, output) = Compare(a, b);
            Assert.True(exit == 1, output);
            Assert.Contains("slot 1 frame 7", output);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [SkippableFact]
    public void The_comparer_fails_when_nothing_is_shared()
    {
        Skip.If(!CanRun("python3", "--version"), "python3 is not on PATH");
        string dir = NewTempDir();
        try
        {
            string a = Write(dir, "m.0.inputs", "0 1 00000001");
            string b = Write(dir, "m.1.inputs", "0 2 00000001");
            Assert.Equal(2, Compare(a, b).Exit);
            // Fewer than two files.
            Assert.Equal(2, Compare(a).Exit);
            // An unreadable line.
            string c = Write(dir, "m.2.inputs", "0 1 00000001", "not a line");
            Assert.Equal(2, Compare(a, c).Exit);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static PlayerInputPayload Payload(int slots, int slot, uint startFrame, params uint[] words)
    {
        var payload = new PlayerInputPayload { NumPlayers = (byte)slots };
        for (int s = 0; s < slots; s++)
        {
            payload.StartFrame.Add(0);
            payload.NumFrames.Add(0);
            payload.InputPerFrame.Add([]);
        }
        payload.StartFrame[slot] = startFrame;
        payload.NumFrames[slot] = (byte)words.Length;
        payload.InputPerFrame[slot].AddRange(words);
        return payload;
    }

    private static string NewTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "inputrecord-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Write(string dir, string name, params string[] lines)
    {
        string path = Path.Combine(dir, name);
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    private static (int Exit, string Output) Compare(params string[] files)
    {
        var start = new ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add(ComparerScript());
        foreach (string file in files) start.ArgumentList.Add(file);
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout + stderr.Result);
    }

    /// <summary>Walks up from the test assembly to the folder that holds OVSRollbackNode/.</summary>
    private static string ComparerScript()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string script = Path.Combine(dir.FullName, "OVSRollbackNode", "tools", "compare-input-records.py");
            if (Directory.Exists(Path.Combine(dir.FullName, "OVSRollbackNode")))
            {
                Assert.True(File.Exists(script), "missing " + script);
                return script;
            }
        }
        throw new FileNotFoundException("no OVSRollbackNode folder above " + AppContext.BaseDirectory);
    }

    private static bool CanRun(string file, params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
