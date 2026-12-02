using Captura.Models;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Reflection;

namespace Captura
{
    public static class FFmpegService
    {
        const string FFmpegExeName = "ffmpeg.exe";

        static readonly object CacheLock = new object();
        static string _cachedPath;
        static string _cachedFolderSetting;

        static FFmpegService()
        {
            // .NET 4.6.1 does not enable TLS 1.2 by default; modern FFmpeg mirrors (GitHub) require it.
            EnableModernTls();
        }

        public static void EnableModernTls()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch
            {
                // Ignore on platforms that do not allow changing the protocol
            }
        }

        static FFmpegSettings GetSettings() => ServiceProvider.Get<FFmpegSettings>();

        /// <summary>
        /// Forces FFmpeg location to be resolved again (e.g. after a download or folder change).
        /// </summary>
        public static void InvalidateCache()
        {
            lock (CacheLock)
            {
                _cachedPath = null;
                _cachedFolderSetting = null;
            }
        }

        static string AppDirectory
        {
            get
            {
                var entry = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();

                // Location is the path of the .exe itself, so take its folder
                return Path.GetDirectoryName(entry.Location);
            }
        }

        static string ResolvePath()
        {
            var settings = GetSettings();

            // 1. Configured FFmpeg folder
            if (!string.IsNullOrWhiteSpace(settings.FolderPath))
            {
                var path = Path.Combine(settings.FolderPath, FFmpegExeName);

                if (File.Exists(path))
                    return path;
            }

            // 2. Application directory
            var appDir = AppDirectory;

            if (!string.IsNullOrEmpty(appDir))
            {
                var cpath = Path.Combine(appDir, FFmpegExeName);

                if (File.Exists(cpath))
                    return cpath;
            }

            // 3. Current working directory
            var cwdPath = Path.GetFullPath(FFmpegExeName);

            if (File.Exists(cwdPath))
                return cwdPath;

            // 4. PATH (searched directly instead of launching a process each time)
            var envPath = Environment.GetEnvironmentVariable("PATH") ?? "";

            foreach (var dir in envPath.Split(Path.PathSeparator).Where(D => !string.IsNullOrWhiteSpace(D)))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), FFmpegExeName);

                    if (File.Exists(candidate))
                        return candidate;
                }
                catch
                {
                    // Invalid PATH entry
                }
            }

            return null;
        }

        static string GetResolvedPath()
        {
            var folderSetting = GetSettings().FolderPath;

            lock (CacheLock)
            {
                // Re-resolve if the folder setting changed or the cached file disappeared
                if (_cachedPath == null
                    || _cachedFolderSetting != folderSetting
                    || !File.Exists(_cachedPath))
                {
                    _cachedPath = ResolvePath();
                    _cachedFolderSetting = folderSetting;
                }

                return _cachedPath;
            }
        }

        public static bool FFmpegExists => GetResolvedPath() != null;

        public static string FFmpegExePath => GetResolvedPath() ?? FFmpegExeName;

        public static void SelectFFmpegFolder()
        {
            var settings = GetSettings();

            var dialogService = ServiceProvider.Get<IDialogService>();

            var folder = dialogService.PickFolder(settings.FolderPath, LanguageManager.Instance.SelectFFmpegFolder);

            if (!string.IsNullOrWhiteSpace(folder))
            {
                settings.FolderPath = folder;

                InvalidateCache();
            }
        }

        public static Action FFmpegDownloader { get; set; }

        public static Process StartFFmpeg(string Arguments, string OutputFileName)
        {
            return StartFFmpeg(Arguments, OutputFileName, out _);
        }

        public static Process StartFFmpeg(string Arguments, string OutputFileName, out FFmpegLogItem LogItem)
        {
            var process = new Process
            {
                StartInfo =
                {
                    FileName = FFmpegExePath,
                    // -hide_banner keeps the log short so the real error is easy to spot.
                    // -y: never stop at the "File exists. Overwrite?" prompt (stdin is redirected, so it would hang forever).
                    Arguments = "-hide_banner -y " + Arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true
                },
                EnableRaisingEvents = true
            };

            var logItem = ServiceProvider.Get<FFmpegLog>().CreateNew(Path.GetFileName(OutputFileName));

            // Record the exact command so problems can be reproduced from the log
            logItem.Write($"> \"{process.StartInfo.FileName}\" {process.StartInfo.Arguments}");

            process.ErrorDataReceived += (S, E) => logItem.Write(E.Data);

            process.Start();

            try
            {
                // Keep the encoder responsive while the UI and capture threads are busy
                process.PriorityClass = ProcessPriorityClass.AboveNormal;
            }
            catch
            {
                // Not critical
            }

            process.BeginErrorReadLine();

            LogItem = logItem;

            return process;
        }

        static string DescribeExitCode(int Code)
        {
            switch (Code)
            {
                case -22: return "Invalid argument";
                case -2: return "File or folder not found";
                case -5: return "I/O error";
                case -12: return "Out of memory";
                case -13: return "Permission denied";
                case -32: return "Broken pipe";
                case -1094995529: return "Invalid data";
                case -1129203192: return "Encoder not found";
                case -1414092869: return "Option not found";
                default: return null;
            }
        }

        /// <summary>
        /// Builds an exception that explains why FFmpeg stopped, including its own error lines.
        /// </summary>
        public static Exception CreateFailure(Process FFmpegProcess, FFmpegLogItem LogItem)
        {
            // Give the stderr reader a moment to receive the final lines
            try { FFmpegProcess.WaitForExit(1000); } catch { }

            var code = 0;

            try { code = FFmpegProcess.ExitCode; } catch { }

            var meaning = DescribeExitCode(code);

            var message = meaning == null
                ? $"FFmpeg stopped unexpectedly (exit code {code})."
                : $"FFmpeg stopped unexpectedly (exit code {code}: {meaning}).";

            var details = LogItem?.GetRecentErrors();

            if (!string.IsNullOrWhiteSpace(details))
                message += Environment.NewLine + Environment.NewLine + "FFmpeg said:" + Environment.NewLine + details;

            message += Environment.NewLine + Environment.NewLine + "Open the FFmpeg Log for the full output.";

            return new Exception(message);
        }

        public static bool WaitForConnection(this NamedPipeServerStream ServerStream, int Timeout)
        {
            var asyncResult = ServerStream.BeginWaitForConnection(Ar => { }, null);

            if (asyncResult.AsyncWaitHandle.WaitOne(Timeout))
            {
                ServerStream.EndWaitForConnection(asyncResult);

                return ServerStream.IsConnected;
            }

            return false;
        }
    }
}
