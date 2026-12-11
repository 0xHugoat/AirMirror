using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AirMirror.Services;

/// <summary>
/// Patterns for the lines UxPlay prints to its standard output (level INFO, so always
/// present). They are the only way to know what the client really sends: the mirror
/// window is resized by us, so its size says nothing about the device.
/// </summary>
public static class EngineLog
{
    /// <summary>
    /// "*** codec is h264: geometry is (w,h)=(498,1080) (source); (x,y)=(0,0); (w,h)=(498,1080)"
    /// Printed by renderers/video_renderer.c at LOGGER_INFO, before the first frame.
    /// </summary>
    private static readonly Regex Geometry = new(
        @"geometry is \(w,h\)=\((?<w>\d+),(?<h>\d+)\)\s*\(source\)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Source video size sent by the client (iPhone 498x1080, iPad 1640x2360…).</summary>
    public static bool TryParseGeometry(string line, out int width, out int height)
    {
        width = 0;
        height = 0;

        var match = Geometry.Match(line);
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups["w"].Value, out width) ||
            !int.TryParse(match.Groups["h"].Value, out height) ||
            width <= 0 || height <= 0)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// The iPhone sends stream statistics, and UxPlay prints the raw plist to stdout:
    /// about 40 XML lines per second. They used to be forwarded to the log, which made it
    /// unreadable and forced a 200-line text box rewrite twice a second. This parser eats
    /// that XML and emits one readable summary per block instead.
    /// </summary>
    public sealed class StreamStatsParser
    {
        private readonly Dictionary<string, double> _values = new(StringComparer.Ordinal);
        private string? _key;

        /// <summary>
        /// True when the line belongs to a statistics plist (and must not reach the log).
        /// <paramref name="summary"/> carries the one-line digest when a block closes.
        /// </summary>
        public bool Feed(string line, out string? summary)
        {
            summary = null;
            var text = line.Trim();

            if (text.StartsWith("<key>", StringComparison.Ordinal))
            {
                var end = text.IndexOf("</key>", StringComparison.Ordinal);
                _key = end > 5 ? text[5..end] : null;
                return true;
            }

            if (text.StartsWith('<'))
            {
                // <integer>60</integer>, <real>…</real>, <dict>, </plist>, <array>…
                if (_key is not null && TryReadNumber(text, out var value))
                {
                    _values[_key] = value;
                    _key = null;
                }

                if (text.StartsWith("</plist>", StringComparison.Ordinal))
                {
                    summary = BuildSummary();
                    _values.Clear();
                }

                return true;
            }

            return false;
        }

        private static bool TryReadNumber(string text, out double value)
        {
            value = 0;
            var open = text.IndexOf('>');
            var close = text.IndexOf("</", StringComparison.Ordinal);
            if (open < 0 || close <= open)
            {
                return false;
            }

            return double.TryParse(text[(open + 1)..close], NumberStyles.Float,
                CultureInfo.InvariantCulture, out value);
        }

        private string? BuildSummary()
        {
            if (_values.Count == 0)
            {
                return null;
            }

            double Read(params string[] keys)
            {
                foreach (var key in keys)
                {
                    if (_values.TryGetValue(key, out var v))
                    {
                        return v;
                    }
                }

                return 0;
            }

            var sent = Read("sentFramesAvg", "submitSurfaceFPS", "beforeEncoderFPS");
            var drawn = Read("encoderCurrentFPS", "renderedFPS", "submitSurfaceFPS");
            var dropped = Read("encoderDropFPS") + Read("idleDropFPS");
            var rtt = Read("rttAvg");

            if (sent <= 0 && rtt <= 0)
            {
                return null;
            }

            var parts = new List<string>(3);
            if (sent > 0)
            {
                parts.Add($"{sent:0} fps sent");
            }

            if (drawn > 0 && Math.Abs(drawn - sent) >= 1)
            {
                parts.Add($"{drawn:0} fps rendered");
            }

            parts.Add(dropped > 0 ? $"{dropped:0} dropped" : "no drop");
            if (rtt > 0)
            {
                parts.Add($"RTT {rtt:0} ms");
            }

            return "Stream: " + string.Join(", ", parts);
        }
    }
}
