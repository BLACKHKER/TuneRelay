// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Threading;

namespace TuneRelay
{
    internal sealed class Engine : IDisposable
    {
        private readonly Dispatcher dispatcher;
        private readonly Action<Dictionary<string,object>> update;
        private readonly Action<string> stopped;
        private Process child;
        internal Engine(Dispatcher dispatcher, Action<Dictionary<string,object>> update, Action<string> stopped)
        { this.dispatcher = dispatcher; this.update = update; this.stopped = stopped; }

        internal void Start()
        {
            string root = Program.Root;
            var process = new Process();
            process.StartInfo = new ProcessStartInfo {
                FileName = Path.Combine(root, @"engine\TuneRelay.Audio.exe"),
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            // End-of-stream arrives after all output lines, including the final "ended" event.
            string lastError = "";
            process.ErrorDataReceived += (s, e) => { if (!String.IsNullOrEmpty(e.Data)) lastError = e.Data; };
            process.OutputDataReceived += (s, e) => {
                string line = e.Data;
                dispatcher.BeginInvoke(new Action(() => {
                    if (child != process) return;
                    if (line == null) {
                        CloseProcess(process);
                        stopped(String.IsNullOrEmpty(lastError) ? "音频服务已退出" : lastError);
                        return;
                    }
                    try {
                        var message = Preferences.Json.Deserialize<Dictionary<string,object>>(line);
                        if (message != null && message.ContainsKey("event")) update(message);
                    } catch (ArgumentException error) { stopped(error.Message); }
                }));
            };
            try {
                process.Start();
                child = process;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            } catch { process.Dispose(); throw; }
        }

        internal bool Send(object command)
        {
            var process = child;
            if (process == null) return false;
            try {
                // ASCII JSON works on every Windows code page, including for Unicode receiver names.
                string json = Preferences.Json.Serialize(command);
                var wire = new StringBuilder(json.Length);
                foreach (char c in json) {
                    if (c < 128) wire.Append(c);
                    else wire.Append("\\u").Append(((int)c).ToString("x4"));
                }
                process.StandardInput.WriteLine(wire.ToString());
                process.StandardInput.Flush();
                return true;
            } catch (IOException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        private void CloseProcess(Process process)
        {
            child = null;
            process.Dispose();
        }

        public void Dispose()
        {
            var process = child;
            if (process == null) return;
            Send(new {cmd="shutdown"});
            try {
                process.StandardInput.Close();
                // EOF also releases audio when Windows closes the GUI unexpectedly.
                process.WaitForExit(6500);
            } catch (InvalidOperationException) { }
            CloseProcess(process);
        }
    }
}
