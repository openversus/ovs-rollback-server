// InputRecord.cs
using System;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;
using OVS.Rollback.Models;

namespace OVS.Rollback.Core
{
    /// <summary>
    /// Writes down every (slot, frame, input word) the engine sent one recipient, first time only, as one
    /// <c>slot frame word</c> line each (decimal, decimal, 8 lowercase hex digits, "\n"). A frame is written only when it
    /// is above the highest frame already written for its slot, which starts at 0, so frame 0 and the one-frame resends
    /// from the recipient's last acked frame are never written. <c>compare-input-records.py</c> (OVSRollbackNode/tools)
    /// checks that several records agree. A failure to open or write is logged once and turns the record off; nothing
    /// here throws into the tick.
    /// </summary>
    internal sealed class InputRecord : IDisposable
    {
        private readonly string _path;
        private readonly ILogger? _logger;
        private readonly uint[] _highest;
        private StreamWriter? _writer;

        public InputRecord(string path, int teamSlots, ILogger? logger = null)
        {
            _path = path;
            _logger = logger;
            _highest = new uint[Math.Max(0, teamSlots)];
            try
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                _writer = new StreamWriter(
                    new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read),
                    new UTF8Encoding(false)) { NewLine = "\n" };
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        /// <summary>Whether the record is still writing (false after a failure or Dispose).</summary>
        public bool IsOn => _writer != null;

        /// <summary>Appends the frames of <paramref name="payload"/> above each slot's highest recorded frame.</summary>
        public void Sent(PlayerInputPayload payload)
        {
            var writer = _writer;
            if (writer == null) return;
            try
            {
                Span<char> line = stackalloc char[40];
                int slots = Math.Min(_highest.Length,
                    Math.Min(payload.StartFrame.Count, Math.Min(payload.NumFrames.Count, payload.InputPerFrame.Count)));
                for (int slot = 0; slot < slots; slot++)
                {
                    var words = payload.InputPerFrame[slot];
                    int count = Math.Min(payload.NumFrames[slot], words.Count);
                    uint start = payload.StartFrame[slot];
                    for (int i = 0; i < count; i++)
                    {
                        uint frame = start + (uint)i;
                        if (frame <= _highest[slot]) continue;
                        _highest[slot] = frame;

                        slot.TryFormat(line, out int n, default, CultureInfo.InvariantCulture);
                        line[n++] = ' ';
                        frame.TryFormat(line[n..], out int m, default, CultureInfo.InvariantCulture);
                        n += m;
                        line[n++] = ' ';
                        words[i].TryFormat(line[n..], out m, "x8", CultureInfo.InvariantCulture);
                        n += m;
                        line[n++] = '\n';
                        writer.Write(line[..n]);
                    }
                }
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        /// <summary>Pushes what was written to the file.</summary>
        public void Flush()
        {
            try
            {
                _writer?.Flush();
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        public void Dispose()
        {
            var writer = _writer;
            if (writer == null) return;
            try
            {
                writer.Dispose();
            }
            catch (Exception e)
            {
                Fail(e);
            }
            _writer = null;
        }

        private void Fail(Exception e)
        {
            var writer = _writer;
            _writer = null;
            try { writer?.Dispose(); } catch { /* already failed; the first error is the one logged */ }
            _logger?.LogWarning(e, "Input record {Path} failed and is off: {Message}", _path, e.Message);
        }
    }
}
