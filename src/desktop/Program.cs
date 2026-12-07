// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Markup;

[assembly: AssemblyTitle("TuneRelay")]
[assembly: AssemblyProduct("TuneRelay")]

namespace TuneRelay
{
    internal static class Program
    {
        internal static readonly string Root = AppDomain.CurrentDomain.BaseDirectory;
        private static string InstanceName(string name, string directory)
        {
            using (var hash = SHA256.Create()) {
                byte[] id = hash.ComputeHash(Encoding.UTF8.GetBytes(directory.ToUpperInvariant()));
                return @"Local\" + name + ".Desktop." + BitConverter.ToString(id,0,10);
            }
        }

        private static void StopPreviousInstance()
        {
            string previous = InstanceName(Release.PreviousName, Preferences.PreviousDirectoryPath);
            EventWaitHandle stop;
            if (!EventWaitHandle.TryOpenExisting(previous + ".Exit", out stop)) return;
            using (stop) stop.Set();
            try {
                using (var guard = Mutex.OpenExisting(previous)) {
                    try {
                        if (!guard.WaitOne(10000)) throw new IOException("请先退出旧版程序，再打开 TuneRelay。");
                    } catch (AbandonedMutexException) { }
                    guard.ReleaseMutex();
                }
            } catch (WaitHandleCannotBeOpenedException) { }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            bool quit = Array.IndexOf(args, "--exit") >= 0;
            bool tray = Array.IndexOf(args, "--tray") >= 0;
            string instance = InstanceName("TuneRelay", Preferences.DirectoryPath);
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, instance + ".Show"))
            using (var stop = new EventWaitHandle(false, EventResetMode.AutoReset, instance + ".Exit"))
            using (var guard = new Mutex(false, instance)) {
                bool owner;
                try { owner = guard.WaitOne(0); }
                catch (AbandonedMutexException) { owner = true; }
                if (!owner) {
                    if (quit) {
                        stop.Set();
                        try { if (guard.WaitOne(10000)) guard.ReleaseMutex(); }
                        catch (AbandonedMutexException) { guard.ReleaseMutex(); }
                    } else show.Set();
                    return 0;
                }
                try {
                    if (quit) return 0;
                    StopPreviousInstance();
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    Window window;
                    using (Stream xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))
                        window = (Window)XamlReader.Load(xaml);
                    window.Title = "TuneRelay " + Release.Version;
                    window.Height = Math.Min(window.Height, SystemParameters.WorkArea.Height - 32);
                    var desktop = new Desktop(window);
                    app.MainWindow = window;
                    app.SessionEnding += (s, e) => desktop.Quit();
                    var listenShow = ThreadPool.RegisterWaitForSingleObject(show,
                        (s, t) => app.Dispatcher.BeginInvoke(new Action(desktop.Show)), null, -1, false);
                    var listenExit = ThreadPool.RegisterWaitForSingleObject(stop,
                        (s, t) => app.Dispatcher.BeginInvoke(new Action(desktop.Quit)), null, -1, false);
                    try { desktop.Start(tray); return app.Run(); }
                    finally { listenShow.Unregister(null); listenExit.Unregister(null); desktop.Dispose(); }
                }
                catch (Exception error) {
                    MessageBox.Show(error.GetBaseException().Message, "TuneRelay", MessageBoxButton.OK,
                                    MessageBoxImage.Error);
                    return 1;
                }
                finally { guard.ReleaseMutex(); }
            }
        }
    }
}
