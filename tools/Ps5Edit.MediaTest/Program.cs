using Ps5Edit.MediaTest;

if (args.Length < 2)
{
    Console.WriteLine("""
        mediatest packets <file>...                       interleaving of audio and video
        mediatest md5 <file> <gop> <count>                NVDEC output against ffmpeg, frame by frame
        mediatest bench <file>                            what limits the scanner
        mediatest scan <file> [first] [count]             keyframe scanner speed and order
        mediatest render <file> <ms> <outdir>             shader output against the CPU tone mapper
        mediatest audio <file>                            Opus decoder against ffmpeg, with sample offset
        mediatest play <long> <short> [seek|play|edit|silent|busy|mixed <file>...]
                                                          the real player in a window, unattended
        mediatest robust <file>                           error handling with this file, whatever is wrong with it (or with the GPU)
        mediatest leak <file>                             open and close the player many times
        """);
    return 1;
}
return args[0] switch
{
    "packets" => Checks.Packets(args[1..]),
    "md5" => Checks.Md5(args[1], int.Parse(args[2]), int.Parse(args[3])),
    "bench" => Bench.Run(args[1]),
    "scan" => Checks.Scan(args[1], args.Length > 2 ? int.Parse(args[2]) : 0, args.Length > 3 ? int.Parse(args[3]) : int.MaxValue),
    "render" => RenderCheck.Run(args[1], long.Parse(args[2]), args[3]),
    "audio" => AudioCheck.Run(args[1], 40),
    "play" => PlaybackTest.Run(args[1], args[2], args.Length > 3 ? args[3] : "all", args.Length > 4 ? args[4..] : []),
    "robust" => RobustTest.Run(args[1]),
    "leak" => LeakTest.Run(args[1], args.Length > 2 ? args[2] : ""),
    _ => 1
};
