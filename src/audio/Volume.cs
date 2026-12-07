// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace TuneRelay.Audio
{
    // The receiver owns the volume; PCM samples and the Windows mixer are unchanged.
    internal sealed class SpeakerVolume
    {
        private readonly Control control;
        private readonly string uri;
        private bool getParameter = true;
        private static readonly int[] Optional = Enumerable.Range(300, 300).ToArray();
        internal SpeakerVolume(Control control, string uri) { this.control = control; this.uri = uri; }

        internal static double ToDecibels(int percent)
        {
            if (percent < 0 || percent > 100) throw new ArgumentOutOfRangeException(nameof(percent));
            return percent == 0 ? -144.0 : -30.0 + percent * 0.3;
        }
        internal static int? FromDecibels(double value)
        {
            if (Double.IsNaN(value) || Double.IsInfinity(value) || value > 0 || value < -144) return null;
            return value <= -30 ? 0 : (int)Math.Round((value + 30) / 0.3);
        }
        internal static int? Parse(byte[] body)
        {
            foreach (string line in Wire.Ascii.GetString(body).Split('\n')) {
                int colon = line.IndexOf(':');
                double value;
                if (colon >= 0 && line.Substring(0, colon).Trim().Equals("volume", StringComparison.OrdinalIgnoreCase) &&
                    Double.TryParse(line.Substring(colon + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                    return FromDecibels(value);
            }
            return null;
        }
        internal int? Read()
        {
            if (getParameter) {
                Reply reply = control.Request("GET_PARAMETER", uri, Wire.Ascii.GetBytes("volume\r\n"),
                                              "text/parameters", null, Optional);
                if (reply.Code >= 200 && reply.Code < 300) {
                    int? percent = Parse(reply.Body);
                    if (percent.HasValue) return percent;
                }
                getParameter = false;
            }
            Reply info = control.Request("GET", "/info", null, null, null, Optional);
            if (info.Code >= 200 && info.Code < 300 && BinaryPlist.IsBinary(info.Body)) {
                Dictionary<string,object> fields;
                try { fields = BinaryPlist.Decode(info.Body) as Dictionary<string, object>; }
                catch (InvalidDataException) { return null; }
                object value;
                if (fields != null && fields.TryGetValue("initialVolume", out value) &&
                    (value is double || value is float || value is int || value is long))
                    return FromDecibels(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            }
            return null;
        }
        internal bool Set(int percent)
        {
            string body = "volume: " + ToDecibels(percent).ToString("F6", CultureInfo.InvariantCulture) + "\r\n";
            Reply reply = control.Request("SET_PARAMETER", uri, Wire.Ascii.GetBytes(body), "text/parameters", null, Optional);
            return reply.Code >= 200 && reply.Code < 300;
        }
    }
}
