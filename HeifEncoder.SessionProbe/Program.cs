internal static class Program
{
    public static void Main(string[] args)
    {
        try
        {
            string encoderArg = args.Length >= 1 ? args[0] : "nvenc";
            if (encoderArg is "-h" or "--help" or "/?")
            {
                PrintUsage();
                return;
            }

            int qp = args.Length >= 2 && int.TryParse(args[1], out var qpVal) ? qpVal : 25;
            int maxToTry = args.Length >= 3 && int.TryParse(args[2], out var maxVal) ? maxVal : 256;
            string mode = args.Length >= 4 ? args[3] : "create+enc";
            int width = args.Length >= 5 && int.TryParse(args[4], out var wVal) ? wVal : 256;
            int height = args.Length >= 6 && int.TryParse(args[5], out var hVal) ? hVal : 256;

            var encoder = ParseEncoder(encoderArg);
            var available = HeifEncoder.GetAvailableEncoders();
            Console.WriteLine($"AvailableEncoders={available}");
            Console.WriteLine($"Probing encoder={encoder}, qp={qp}, max={maxToTry}, mode={mode}, size={width}x{height}");

            int ok = Probe(encoder, qp, maxToTry, mode, width, height);
            Console.WriteLine($"MaxConcurrentSessions={ok}");
        }
        catch (DllNotFoundException ex)
        {
            Console.WriteLine("HeifEncoder.dll not found next to the probe exe. Build should have copied it automatically.");
            Console.WriteLine(ex.Message);
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex);
        }
    }

    private static HeifEncoder.Encoder ParseEncoder(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return HeifEncoder.Encoder.Nvenc;
        s = s.Trim();
        if (string.Equals(s, "nvenc", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "hevc_nvenc", StringComparison.OrdinalIgnoreCase)) return HeifEncoder.Encoder.Nvenc;
        if (string.Equals(s, "qsv", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "intel", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "hevc_qsv", StringComparison.OrdinalIgnoreCase)) return HeifEncoder.Encoder.IntelQsv;
        if (string.Equals(s, "amf", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "hevc_amf", StringComparison.OrdinalIgnoreCase)) return HeifEncoder.Encoder.Amf;
        throw new ArgumentOutOfRangeException(nameof(s), "Unknown encoder: " + s);
    }

    private static int Probe(HeifEncoder.Encoder encoder, int qp, int maxToTry, string mode, int width, int height)
    {
        if (maxToTry <= 0) return 0;
        mode = (mode ?? "").Trim();
        bool createOnly = mode.Equals("create", StringComparison.OrdinalIgnoreCase);
        bool createAndEnc = mode.Equals("create+enc", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(mode);
        if (!createOnly && !createAndEnc)
            throw new ArgumentOutOfRangeException(nameof(mode), "mode must be create or create+enc");

        byte[] raw;
        int stride;
        if (createAndEnc)
        {
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException("width/height");
            stride = checked(width * 4);
            raw = new byte[checked(stride * height)];
            for (int i = 0; i < raw.Length; i += 4)
            {
                raw[i + 0] = 0;
                raw[i + 1] = 128;
                raw[i + 2] = 255;
                raw[i + 3] = 255;
            }
        }
        else
        {
            raw = Array.Empty<byte>();
            stride = 0;
            width = 0;
            height = 0;
        }

        var encoders = new List<HeifEncoder>(capacity: Math.Min(maxToTry, 256));
        int count = 0;
        try
        {
            for (int i = 0; i < maxToTry; i++)
            {
                try
                {
                    var e = new HeifEncoder(qp, encoder);

                    if (createAndEnc)
                    {
                        _ = e.EncodeRawToCountingSink(raw, stride, width, height, HeifEncoder.RawPixelFormat.Bgra32);
                        Console.WriteLine($"created+encoded={count + 1}");
                    }
                    else
                    {
                        if ((count + 1) % 5 == 0) Console.WriteLine($"created={count + 1}");
                    }

                    encoders.Add(e);
                    count++;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Create/encode failed at n={count + 1}: {ex.Message}");
                    break;
                }
            }

            return count;
        }
        finally
        {
            for (int i = encoders.Count - 1; i >= 0; i--)
            {
                try { encoders[i].Dispose(); } catch { }
            }
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("用法：");
        Console.WriteLine("  HeifEncoder.SessionProbe.exe [encoder] [qp] [max] [mode] [width] [height]");
        Console.WriteLine();
        Console.WriteLine("encoder：");
        Console.WriteLine("  nvenc | amf | qsv | <ffmpeg encoder name>");
        Console.WriteLine();
        Console.WriteLine("mode：");
        Console.WriteLine("  create      (默认)只创建 native 句柄");
        Console.WriteLine("  create+enc  创建句柄并编码 1 帧 raw，用于强制打开编码器(验证可用性)");
        Console.WriteLine();
        Console.WriteLine("示例：");
        Console.WriteLine("  HeifEncoder.SessionProbe.exe nvenc 25 64 create");
        Console.WriteLine("  HeifEncoder.SessionProbe.exe nvenc 25 64 create+enc 256 256");
    }
}
