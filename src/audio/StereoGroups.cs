// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TuneRelay.Audio
{
    internal static class StereoGroups
    {
        private static string ModelFamily(string model) { return model.Replace("AudioAccessorySingle","AudioAccessory"); }
        internal static string PairId(string value)
        {
            Guid id;
            return Guid.TryParse(value, out id) && id != Guid.Empty ? id.ToString().ToUpperInvariant() : "";
        }
        internal static List<Dictionary<string, object>> Combine(List<Dictionary<string, object>> devices)
        {
            var result = devices.Where(d => d.Str("stereoId") == "").ToList();
            foreach (var group in devices.Where(d => d.Str("stereoId") != "").GroupBy(d => d.Str("stereoId"))) {
                var members = group.OrderBy(d => d.Str("id"), StringComparer.Ordinal).ToArray();
                var first = members[0];
                result.Add(Wire.Map("id", "stereo:"+group.Key, "stereoId", group.Key,
                    "name", first.Str("groupName", first.Str("name")), "host", first.Str("host"),
                    "port", first["port"], "model", first.Str("model"), "version", first.Str("version"), "members", members));
            }
            return result.OrderBy(d => d.Str("name"), StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        internal static Dictionary<string, object>[] Members(Dictionary<string, object> target)
        {
            var sequence = target.Get("members") as System.Collections.IEnumerable;
            var members = sequence == null ? new Dictionary<string, object>[0] : sequence.Cast<object>()
                .OfType<Dictionary<string, object>>().ToArray();
            string pair = PairId(target.Str("stereoId"));
            if (pair == "" || members.Length != 2)
                throw new IOException("立体声组合需要两台 HomePod 均在线，请刷新设备列表后重试。");
            if (members.Any(m => PairId(m.Str("stereoId")) != pair || Wire.Id(m.Str("id")) == "" ||
                !m.Str("model").StartsWith("AudioAccessory", StringComparison.Ordinal)) ||
                ModelFamily(members[0].Str("model")) != ModelFamily(members[1].Str("model")) ||
                members[0].Str("id") == members[1].Str("id") ||
                members[0].Str("host") == members[1].Str("host"))
                throw new AccessError("设备未广播有效的同型号立体声组合，请先在家庭 App 中完成配对。");
            return members;
        }
    }
}
