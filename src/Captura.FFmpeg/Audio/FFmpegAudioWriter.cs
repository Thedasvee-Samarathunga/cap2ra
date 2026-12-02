using Captura.Audio;
using System;
using System.Diagnostics;
using System.IO;

namespace Captura.Models
{
    class FFmpegAudioWriter : IAudioFileWriter
    {
        readonly Process _ffmpegProcess;
        readonly FFmpegLogItem _logItem;
        readonly Stream _ffmpegIn;
        bool _disposed;

        public FFmpegAudioWriter(string FileName, int AudioQuality, FFmpegAudioArgsProvider AudioArgsProvider, int Frequency = 44100, int Channels = 2)
        {
            var argsBuilder = new FFmpegArgsBuilder();

            argsBuilder.AddStdIn()
                .SetFormat("s16le")
                .SetAudioCodec("pcm_s16le")
                .SetAudioFrequency(Frequency)
                .SetAudioChannels(Channels)
                .DisableVideo();

            argsBuilder.AddOutputFile(FileName)
                .AddArg(AudioArgsProvider(AudioQuality));

            _ffmpegProcess = FFmpegService.StartFFmpeg(argsBuilder.GetArgs(), FileName, out _logItem);

            _ffmpegIn = _ffmpegProcess.StandardInput.BaseStream;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            try
            {
                _ffmpegIn.Flush();
                _ffmpegIn.Close();
            }
            catch (IOException)
            {
                // FFmpeg already exited; the reason is in the FFmpeg log
            }

            _ffmpegProcess.WaitForExit();
            _ffmpegProcess.Dispose();
        }

        public void Flush()
        {
            try
            {
                _ffmpegIn.Flush();
            }
            catch (IOException) when (_ffmpegProcess.HasExited)
            {
                throw FFmpegService.CreateFailure(_ffmpegProcess, _logItem);
            }
        }

        public void Write(byte[] Data, int Offset, int Count)
        {
            if (_ffmpegProcess.HasExited)
                throw FFmpegService.CreateFailure(_ffmpegProcess, _logItem);

            try
            {
                _ffmpegIn.Write(Data, Offset, Count);
            }
            catch (IOException) when (_ffmpegProcess.HasExited)
            {
                // Broken pipe because FFmpeg quit: report the real FFmpeg error instead
                throw FFmpegService.CreateFailure(_ffmpegProcess, _logItem);
            }
        }
    }
}
