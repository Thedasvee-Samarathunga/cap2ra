using System.IO;

namespace Captura.Models
{
    // ReSharper disable once InconsistentNaming
    public class FFmpegPostProcessingWriter : IVideoFileWriter
    {
        readonly IVideoFileWriter _ffMpegWriter;
        readonly string _tempFileName;
        readonly FFmpegVideoWriterArgs _args;

        public FFmpegPostProcessingWriter(FFmpegVideoWriterArgs Args)
        {
            _args = Args;

            // Unique .mp4 temp file (GetTempFileName creates a .tmp file and fails once 65535 exist)
            _tempFileName = Path.Combine(Path.GetTempPath(), $"captura-{System.Guid.NewGuid():N}.mp4");

            _ffMpegWriter = FFmpegItem.x264.GetVideoFileWriter(new VideoWriterArgs
            {
                AudioProvider = Args.AudioProvider,
                AudioQuality = Args.AudioQuality,
                FileName = _tempFileName,
                FrameRate = Args.FrameRate,
                ImageProvider = Args.ImageProvider,
                VideoQuality = Args.VideoQuality
            }, "-f mp4");
        }

        /// <inheritdoc />
        public void Dispose()
        {
            try
            {
                _ffMpegWriter.Dispose();

                var argsBuilder = new FFmpegArgsBuilder();

                argsBuilder.AddInputFile(_tempFileName);

                var output = argsBuilder.AddOutputFile(_args.FileName)
                    .AddArg(_args.VideoArgsProvider(_args.VideoQuality))
                    .SetFrameRate(_args.FrameRate);

                if (_args.AudioProvider != null)
                {
                    output.AddArg(_args.AudioArgsProvider(_args.AudioQuality));
                }

                output.AddArg(_args.OutputArgs);

                using (var process = FFmpegService.StartFFmpeg(argsBuilder.GetArgs(), _args.FileName, out var logItem))
                {
                    process.WaitForExit();

                    // Previously a failed conversion was silent and left an empty/missing file
                    if (process.ExitCode != 0)
                        throw FFmpegService.CreateFailure(process, logItem);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(_tempFileName))
                        File.Delete(_tempFileName);
                }
                catch
                {
                    // Temp cleanup is best-effort
                }
            }
        }

        /// <inheritdoc />
        public bool SupportsAudio { get; } = true;

        /// <inheritdoc />
        public void WriteAudio(byte[] Buffer, int Length)
        {
            _ffMpegWriter.WriteAudio(Buffer, Length);
        }

        /// <inheritdoc />
        public void WriteFrame(IBitmapFrame Frame)
        {
            _ffMpegWriter.WriteFrame(Frame);
        }
    }
}
