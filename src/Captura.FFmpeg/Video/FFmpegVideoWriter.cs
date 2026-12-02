using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Threading.Tasks;

namespace Captura.Models
{
    /// <summary>
    /// Encode Video using FFmpeg.exe
    /// </summary>
    public class FFmpegWriter : IVideoFileWriter
    {
        readonly NamedPipeServerStream _audioPipe;

        readonly Process _ffmpegProcess;
        readonly FFmpegLogItem _logItem;
        readonly NamedPipeServerStream _ffmpegIn;

        // Two buffers: the next frame is copied while the previous one is still being written to the pipe
        readonly byte[][] _videoBuffers = new byte[2][];
        int _currentBuffer;

        byte[] _audioBuffer;

        static string GetPipeName() => $"captura-{Guid.NewGuid()}";

        static bool HasCustomFilter(string Args)
        {
            if (string.IsNullOrEmpty(Args))
                return false;

            return Args.Contains("-vf ") || Args.Contains("-filter:v") || Args.Contains("-filter_complex");
        }

        /// <summary>
        /// Creates a new instance of <see cref="FFmpegWriter"/>.
        /// </summary>
        public FFmpegWriter(FFmpegVideoWriterArgs Args)
        {
            var settings = ServiceProvider.Get<FFmpegSettings>();

            var width = Args.ImageProvider.Width;
            var height = Args.ImageProvider.Height;

            var frameSize = width * height * 4;

            _videoBuffers[0] = new byte[frameSize];
            _videoBuffers[1] = new byte[frameSize];

            var videoPipeName = GetPipeName();

            var argsBuilder = new FFmpegArgsBuilder();

            // -thread_queue_size is not passed on the inputs: current FFmpeg builds reject it there
            // (exit code -22) and it is no longer needed since each input runs on its own thread.

            // Captured frames are 32-bit BGRA
            argsBuilder.AddInputPipe(videoPipeName)
                .AddArg($"-framerate {Args.FrameRate}")
                .SetFormat("rawvideo")
                .AddArg("-pix_fmt bgra")
                .SetVideoSize(width, height);

            var videoArgs = Args.VideoArgsProvider(Args.VideoQuality);

            var output = argsBuilder.AddOutputFile(Args.FileName)
                .AddArg(videoArgs)
                .SetFrameRate(Args.FrameRate);

            // BUG FIX (FFmpeg exit code -22 / "Invalid argument"):
            // H.264/HEVC with yuv420p need an even width and height. Regions and windows are often
            // odd-sized (e.g. 1365x767), which makes FFmpeg refuse to open the encoder.
            // Always make the output dimensions even, unless the user supplied their own filter.
            if (!HasCustomFilter(videoArgs) && !HasCustomFilter(Args.OutputArgs))
            {
                if (settings.Resize)
                {
                    var w = settings.ResizeWidth;
                    var h = settings.ResizeHeight;

                    if (w % 2 == 1)
                        ++w;

                    if (h % 2 == 1)
                        ++h;

                    output.AddArg($"-vf scale={w}:{h}");
                }
                else if (width % 2 == 1 || height % 2 == 1)
                {
                    output.AddArg("-vf pad=ceil(iw/2)*2:ceil(ih/2)*2");
                }
            }

            if (Args.AudioProvider != null)
            {
                var audioPipeName = GetPipeName();

                argsBuilder.AddInputPipe(audioPipeName)
                    .SetFormat("s16le")
                    .SetAudioCodec("pcm_s16le")
                    .SetAudioFrequency(Args.Frequency)
                    .SetAudioChannels(Args.Channels);

                output.AddArg(Args.AudioArgsProvider(Args.AudioQuality));

                // UpdatePeriod * Frequency * (Bytes per Second) * Channels * 2
                var audioBufferSize = (int)((1000.0 / Args.FrameRate) * 44.1 * 2 * 2 * 2);

                _audioPipe = new NamedPipeServerStream(audioPipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, audioBufferSize);
            }

            _ffmpegIn = new NamedPipeServerStream(videoPipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, frameSize);

            output.AddArg(Args.OutputArgs);

            _ffmpegProcess = FFmpegService.StartFFmpeg(argsBuilder.GetArgs(), Args.FileName, out _logItem);
        }

        Exception FFmpegFailed()
        {
            return FFmpegService.CreateFailure(_ffmpegProcess, _logItem);
        }

        /// <summary>
        /// Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            // Let pending writes finish so the last frame/audio block is not lost
            // and the pipe is not disposed under an in-flight WriteAsync.
            TryWait(_lastFrameTask);
            TryWait(_lastAudio);

            _ffmpegIn.Dispose();

            _audioPipe?.Dispose();

            _ffmpegProcess.WaitForExit();
            _ffmpegProcess.Dispose();
        }

        static void TryWait(Task Task)
        {
            try
            {
                Task?.Wait();
            }
            catch
            {
                // FFmpeg may already have exited; the error is in the FFmpeg log
            }
        }

        /// <summary>
        /// Gets whether audio is supported.
        /// </summary>
        public bool SupportsAudio { get; } = true;

        bool _firstAudio = true;

        Task _lastAudio;

        /// <summary>
        /// Write audio block to Audio Stream.
        /// </summary>
        /// <param name="Buffer">Buffer containing audio data.</param>
        /// <param name="Length">Length of audio data in bytes.</param>
        public void WriteAudio(byte[] Buffer, int Length)
        {
            if (_ffmpegProcess.HasExited)
            {
                throw FFmpegFailed();
            }

            if (_firstAudio)
            {
                if (!_audioPipe.WaitForConnection(5000))
                {
                    throw new Exception("Cannot connect Audio pipe to FFmpeg");
                }

                _firstAudio = false;
            }

            _lastAudio?.Wait();

            // The caller reuses its buffer, so copy before the async write
            if (_audioBuffer == null || _audioBuffer.Length < Length)
                _audioBuffer = new byte[Length];

            System.Buffer.BlockCopy(Buffer, 0, _audioBuffer, 0, Length);

            _lastAudio = _audioPipe.WriteAsync(_audioBuffer, 0, Length);
        }

        bool _firstFrame = true;

        Task _lastFrameTask;

        /// <summary>
        /// Writes an Image frame.
        /// </summary>
        public void WriteFrame(IBitmapFrame Frame)
        {
            if (_ffmpegProcess.HasExited)
            {
                Frame.Dispose();
                throw FFmpegFailed();
            }

            if (_firstFrame)
            {
                if (!_ffmpegIn.WaitForConnection(5000))
                {
                    Frame.Dispose();

                    throw _ffmpegProcess.HasExited
                        ? FFmpegFailed()
                        : new Exception("Cannot connect Video pipe to FFmpeg");
                }

                _firstFrame = false;
            }

            byte[] buffer;

            if (Frame is RepeatFrame)
            {
                // Repeat: resend the last written buffer, no copy needed
                buffer = _videoBuffers[_currentBuffer];
            }
            else
            {
                // Copy into the idle buffer while the previous write is still in flight
                var next = 1 - _currentBuffer;
                buffer = _videoBuffers[next];

                using (Frame)
                {
                    Frame.CopyTo(buffer, buffer.Length);
                }

                _currentBuffer = next;
            }

            try
            {
                _lastFrameTask?.Wait();
            }
            catch (AggregateException) when (_ffmpegProcess.HasExited)
            {
                // Broken pipe because FFmpeg quit: report the real FFmpeg error instead
                throw FFmpegFailed();
            }

            _lastFrameTask = _ffmpegIn.WriteAsync(buffer, 0, buffer.Length);
        }
    }
}
