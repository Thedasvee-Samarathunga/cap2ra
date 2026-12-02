using System;
using System.Collections.Generic;
// ReSharper disable MemberCanBeProtected.Global
// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ArrangeRedundantParentheses

namespace Captura.Models
{
    public class FFmpegItem : IVideoWriterItem
    {
        // MP4 (x264, AAC)
        public static FFmpegItem x264 { get; } = new FFmpegItem("Mp4 (x264 | AAC)", () => ".mp4", VideoQuality =>
        {
            var settings = ServiceProvider.Get<FFmpegSettings>().X264;

            // quality: 51 (lowest) to 0 (highest)
            var crf = (51 * (100 - VideoQuality)) / 99;

            return $"-vcodec libx264 -crf {crf} -pix_fmt {settings.PixelFormat} -preset {settings.Preset}";
        }, FFmpegAudioItem.Aac);

        // Avi (Xvid, Mp3)
        public static FFmpegItem Avi { get; } = new FFmpegItem("Avi (Xvid | Mp3)", () => ".avi", VideoQuality =>
        {
            // quality: 31 (lowest) to 1 (highest)
            var qscale = 31 - ((VideoQuality - 1) * 30) / 99;

            // Built-in MPEG-4 encoder tagged as Xvid: works with every FFmpeg build (libxvid is often missing)
            return $"-vcodec mpeg4 -vtag xvid -qscale:v {qscale}";
        }, FFmpegAudioItem.Mp3);

        // Gif (No Audio)
        public static FFmpegItem Gif { get; } = new FFmpegItem("Gif (No Audio)", () => ".gif", VideoQuality => "", FFmpegAudioItem.Mp3);

        // MP4 (HEVC Intel QSV, AAC)
        public static FFmpegItem HEVC_QSV { get; } = new FFmpegItem("Mp4 (HEVC Intel QSV | AAC) (Skylake or above)", () => ".mp4",
            VideoQuality =>
            {
                // -load_plugin was removed in FFmpeg 5. global_quality: 51 (lowest) to 1 (highest)
                var q = 51 - ((VideoQuality - 1) * 50) / 99;

                return $"-c:v hevc_qsv -global_quality {q} -preset veryfast -pix_fmt nv12";
            }, FFmpegAudioItem.Aac);

        // MP4 (H.264 NVENC, AAC)
        public static FFmpegItem H264_NVENC { get; } = new FFmpegItem("Mp4 (H.264 NVENC | AAC) (NVIDIA)", () => ".mp4",
            VideoQuality => $"-c:v h264_nvenc -preset p4 -rc vbr -cq {NvencCq(VideoQuality)} -b:v 0 -pix_fmt yuv420p", FFmpegAudioItem.Aac);

        // MP4 (HEVC NVENC, AAC)
        public static FFmpegItem HEVC_NVENC { get; } = new FFmpegItem("Mp4 (HEVC NVENC | AAC) (NVIDIA)", () => ".mp4",
            VideoQuality => $"-c:v hevc_nvenc -preset p5 -rc vbr -cq {NvencCq(VideoQuality)} -b:v 0 -pix_fmt yuv420p", FFmpegAudioItem.Aac);

        // NVENC constant quality: 51 (lowest) to 1 (highest).
        // The old high444p profile / -pixel_format / fast|slow presets are rejected by current NVENC builds.
        static int NvencCq(int VideoQuality) => 51 - ((VideoQuality - 1) * 50) / 99;

        public static IEnumerable<FFmpegItem> Items { get; } = new[]
        {
            x264,
            Avi,
            Gif,
            HEVC_QSV,
            H264_NVENC,
            HEVC_NVENC
        };

        public string Description { get; }
        
        FFmpegItem(string Name, Func<string> Extension, FFmpegVideoArgsProvider VideoArgsProvider, FFmpegAudioArgsProvider AudioArgsProvider, string Description = "")
            : this(Name, Extension, Description)
        {
            _videoArgsProvider = VideoArgsProvider;
            _audioArgsProvider = AudioArgsProvider;
        }

        protected FFmpegItem(string Name, Func<string> Extension, string Description)
        {
            _name = Name;
            _extension = Extension;
            this.Description = Description;
        }

        public FFmpegItem(CustomFFmpegCodec CustomCodec) : this(CustomCodec.Name,
            () => CustomCodec.Extension, "Custom Codec")
        {
            _videoArgsProvider = VideoQuality => CustomCodec.Args;

            _audioArgsProvider = FFmpegAudioItem.Mp3;

            foreach (var audioItem in FFmpegAudioItem.Items)
            {
                if (audioItem.Name.Split(' ')[0] == CustomCodec.AudioFormat)
                {
                    _audioArgsProvider = audioItem.AudioArgsProvider;
                    break;
                }
            }
        }

        readonly Func<string> _extension;

        public string Extension => _extension?.Invoke();

        readonly string _name;
        readonly FFmpegVideoArgsProvider _videoArgsProvider;
        readonly FFmpegAudioArgsProvider _audioArgsProvider;
        public override string ToString() => _name;

        public virtual IVideoFileWriter GetVideoFileWriter(VideoWriterArgs Args)
        {
            return new FFmpegWriter(FFmpegVideoWriterArgs.FromVideoWriterArgs(Args, _videoArgsProvider, _audioArgsProvider));
        }

        public IVideoFileWriter GetVideoFileWriter(VideoWriterArgs Args, string OutputArgs)
        {
            var args = FFmpegVideoWriterArgs.FromVideoWriterArgs(Args, _videoArgsProvider, _audioArgsProvider);
            args.OutputArgs = OutputArgs;

            return new FFmpegWriter(args);
        }
    }
}
