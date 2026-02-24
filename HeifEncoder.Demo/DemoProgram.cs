using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

internal class DemoProgram
{

    private static async Task Main(string[] args)
    {
        // Demo (no benchmarks):
        // - Uses HeifEncoderPool (size-keyed cache)
        // - Can encode one RAW BGRA frame (optionally repeated) to HEIC
        // - Can encode one JPEG, or a whole folder of JPEGs, to HEIC
        //
        // Usage (RAW):
        //   HeifEncoder.Net462Demo.exe --raw --width 10000 --height 10000 --encoder nvenc --qp 25 --n 1 --out <dir>
        //
        // Usage (JPEG):
        //   HeifEncoder.Net462Demo.exe [input.jpg|inputFolder] [outputFolder]
        //
        // Notes:
        // - With NVENC, concurrent encoder sessions are limited (this machine probes ~8).
        // - poolCapacity should be <= session limit; default is 8.

        string baseDir = AppDomain.CurrentDomain.BaseDirectory;

        bool countOnly = HasFlag(args, "--count") || HasFlag(args, "--no-io");
        bool quiet = HasFlag(args, "--quiet");
        bool unique = HasFlag(args, "--unique");
        bool alphaTest = HasFlag(args, "--alpha-test");
        bool alphaTiledTest = HasFlag(args, "--alpha-tiled-test");
        bool alphaPremulTest = HasFlag(args, "--alpha-premul-test");
        bool alphaTiledStress = HasFlag(args, "--alpha-tiled-stress");
        int? tile = TryGetArgInt(args, "--tile");
        int? tileW = TryGetArgInt(args, "--tileW") ?? TryGetArgInt(args, "--tilew");
        int? tileH = TryGetArgInt(args, "--tileH") ?? TryGetArgInt(args, "--tileh");
        string tileModeText = GetArg(args, "--tile-mode", "auto");
        HeifEncoder.TilingMode tilingMode = (HeifEncoder.TilingMode)ParseTilingMode(tileModeText);

        if (tile.HasValue)
        {
            tileW ??= tile.Value;
            tileH ??= tile.Value;
        }
        int qp = GetArgInt(args, "--qp", 25);
        string encoderText = GetArg(args, "--encoder", "nvenc");
        var encoder = ParseEncoder(encoderText);

        string outputDir = GetArg(args, "--out", args.Length > 1 ? args[1] : baseDir);
        Directory.CreateDirectory(outputDir);


        //int width = GetArgInt(args, "--width", 8872);
        //int height = GetArgInt(args, "--height", 4368);
        //int n = GetArgInt(args, "--n", (width >= 8000 || height >= 8000) ? 1 : 1000);
        tileH ??= 2000;
        tileW ??= 2000;
        tilingMode = HeifEncoder.TilingMode.Force;

        using var enc = new HeifEncoder(qp: qp, encoder: encoder, tileWidth: tileW, tileHeight: tileH, tilingMode: tilingMode);
        RunRawDemo(enc, outputDir, 10000, 10000, 1, true, quiet, unique);
        RunRawDemo(enc, outputDir, 10000, 10000, 1, true, quiet, unique);
        RunRawDemo(enc, outputDir, 10000, 10000, 1, true, quiet, unique);
        RunRawDemo(enc, outputDir, 10000, 10000, 10, true, quiet, unique);

        if (alphaTest)
        {
            RunAlphaDemo(outputDir, qp: qp, encoder: encoder);
        }

        if (alphaTiledTest)
        {
            RunAlphaTiledDemo(outputDir, qp: qp, encoder: encoder, tileW: tileW ?? 512, tileH: tileH ?? 512);
        }

        if (alphaPremulTest)
        {
            RunAlphaPremulDemo(outputDir, qp: qp, encoder: encoder);
        }

        if (alphaTiledStress)
        {
            int stressW = TryGetArgInt(args, "--stress-w") ?? 10000;
            int stressH = TryGetArgInt(args, "--stress-h") ?? 10000;
            int stressTileW = TryGetArgInt(args, "--stress-tilew") ?? (tileW ?? 2000);
            int stressTileH = TryGetArgInt(args, "--stress-tileh") ?? (tileH ?? 2000);
            RunAlphaTiledStressDemo(outputDir, qp: qp, encoder: encoder, width: stressW, height: stressH, tileW: stressTileW, tileH: stressTileH);
        }
        //RunRawDemo(enc, outputDir, 8872, 4368, 1, countOnly, quiet, unique);

        var jpegBytes = File.ReadAllBytes(@"input.jpg");
        Stopwatch s = Stopwatch.StartNew();
        for (int i = 0; i < 10; i++)
        {
            enc.EncodeJpeg(jpegBytes);
        }
        Console.WriteLine($"Encode Jpeg Bytes {s.ElapsedMilliseconds / 10}ms");

        var batchTask = Task.Run(() =>
        {
            // Batch JPEG: parallel decode, single-thread encode
            Stopwatch s = Stopwatch.StartNew();
            var fileInputs = new[]
            {
                new HeifEncoder.JpegFileInputParams { InputJpegPath = @"input.jpg", OutputJpegPath = Path.Combine(outputDir, "batch_file_1.heic") },
                new HeifEncoder.JpegFileInputParams { InputJpegPath = @"input.jpg", OutputJpegPath = Path.Combine(outputDir, "batch_file_2.heic") },
                new HeifEncoder.JpegFileInputParams { InputJpegPath = @"input.jpg", OutputJpegPath = Path.Combine(outputDir, "batch_file_3.heic") },
                new HeifEncoder.JpegFileInputParams { InputJpegPath = @"input.jpg", OutputJpegPath = Path.Combine(outputDir, "batch_file_4.heic") },
                new HeifEncoder.JpegFileInputParams { InputJpegPath = @"input.jpg", OutputJpegPath = Path.Combine(outputDir, "batch_file_5.heic") },
            };

            int fileStarted = 0;
            int fileCompleted = 0;
            foreach (var evt in enc.EncodeJpegToFile(fileInputs))
            {
                switch (evt.Status)
                {
                    case HeifEncoder.EncodeStatus.Started:
                        fileStarted++;
                        break;
                    case HeifEncoder.EncodeStatus.Completed:
                        fileCompleted++;
                        if (fileCompleted > fileStarted) throw new InvalidOperationException("File batch event order violation: Completed before Started");
                        if (!File.Exists(evt.Input.OutputJpegPath)) throw new FileNotFoundException("Batch output file not found", evt.Input.OutputJpegPath);
                        var fi = new FileInfo(evt.Input.OutputJpegPath);
                        if (fi.Length <= 0) throw new InvalidOperationException("Batch output file is empty: " + evt.Input.OutputJpegPath);
                        break;
                    default:
                        throw new InvalidOperationException("Unknown EncodeStatus: " + evt.Status);
                }
            }
            if (fileStarted != fileInputs.Length || fileCompleted != fileInputs.Length)
                throw new InvalidOperationException($"File batch event count mismatch: started={fileStarted}, completed={fileCompleted}, expected={fileInputs.Length}");

            Console.WriteLine($"EncodeJpegToFile Enumerate {s.ElapsedMilliseconds / Math.Max(1, fileCompleted)}ms");

            s.Restart();
            using (var out1 = new FileStream(Path.Combine(outputDir, "batch_stream_1.heic"), FileMode.Create, FileAccess.Write, FileShare.Read))
            using (var out2 = new FileStream(Path.Combine(outputDir, "batch_stream_2.heic"), FileMode.Create, FileAccess.Write, FileShare.Read))
            using (var out3 = new FileStream(Path.Combine(outputDir, "batch_stream_3.heic"), FileMode.Create, FileAccess.Write, FileShare.Read))
            using (var out4 = new FileStream(Path.Combine(outputDir, "batch_stream_4.heic"), FileMode.Create, FileAccess.Write, FileShare.Read))
            using (var out5 = new FileStream(Path.Combine(outputDir, "batch_stream_5.heic"), FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                var streamInputs = new[]
                {
                    new HeifEncoder.JpegStreamInputParams { InputJpegStream = File.OpenRead(@"input.jpg"), OutputJpegStream = out1 },
                    new HeifEncoder.JpegStreamInputParams { InputJpegStream = File.OpenRead(@"input.jpg"), OutputJpegStream = out2 },
                    new HeifEncoder.JpegStreamInputParams { InputJpegStream = File.OpenRead(@"input.jpg"), OutputJpegStream = out3 },
                    new HeifEncoder.JpegStreamInputParams { InputJpegStream = File.OpenRead(@"input.jpg"), OutputJpegStream = out4 },
                    new HeifEncoder.JpegStreamInputParams { InputJpegStream = File.OpenRead(@"input.jpg"), OutputJpegStream = out5 },
                };

                int streamStarted = 0;
                int streamCompleted = 0;
                foreach (var evt in enc.EncodeJpegToStream(streamInputs))
                {
                    switch (evt.Status)
                    {
                        case HeifEncoder.EncodeStatus.Started:
                            streamStarted++;
                            break;
                        case HeifEncoder.EncodeStatus.Completed:
                            streamCompleted++;
                            if (streamCompleted > streamStarted) throw new InvalidOperationException("Stream batch event order violation: Completed before Started");
                            Console.WriteLine($"Jpeg Enumerate Stream Item Completed Time: {evt.Duration.TotalMilliseconds}ms");
                            // For FileStream outputs, Length should be > 0 after encoding.
                            if (evt.Input.OutputJpegStream.CanSeek && evt.Input.OutputJpegStream.Length <= 0)
                                throw new InvalidOperationException("Batch output stream is empty");
                            break;
                        default:
                            throw new InvalidOperationException("Unknown EncodeStatus: " + evt.Status);
                    }
                }
                if (streamStarted != streamInputs.Length || streamCompleted != streamInputs.Length)
                    throw new InvalidOperationException($"Stream batch event count mismatch: started={streamStarted}, completed={streamCompleted}, expected={streamInputs.Length}");
            }
            Console.WriteLine($"EncodeJpegToStream Enumerate {s.ElapsedMilliseconds / 5}ms");
        });
        if (!batchTask.Wait(TimeSpan.FromSeconds(30)))
            throw new TimeoutException("Batch JPEG demo timed out after 30 seconds");

        RunRawDemo(enc, outputDir, 8871, 4368, 10, true, quiet, unique);
        //Console.ReadLine();
        return;

        //using var jpegEnc = new HeifEncoder(qp: qp, encoder: encoder, tileWidth: tileW, tileHeight: tileH, tilingMode: tilingMode);
        //string inputPath = args.Length > 0 ? args[0] : Path.Combine(baseDir, "input.jpg");
        //if (Directory.Exists(inputPath))
        //{
        //    RunJpegFolderDemo(jpegEnc, inputPath, outputDir);
        //}
        //else
        //{
        //    RunSingleJpegDemo(jpegEnc, inputPath, outputDir);
        //}
    }
    private static void RunRawDemo(HeifEncoder enc, string outputDir, int width, int height, int n, bool countOnly, bool quiet, bool unique)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (n <= 0) throw new ArgumentOutOfRangeException(nameof(n));

        Console.WriteLine($"AvailableEncoders={HeifEncoder.GetAvailableEncoders()}");
        Console.WriteLine($"RAW demo: {width}x{height} BGRA32, n={n}, countOnly={countOnly}, unique={unique}");

        var raw = new byte[checked(width * height * 4)];
        for (int i = 0; i < raw.Length; i += 4)
        {
            raw[i + 0] = (byte)(i);
            raw[i + 1] = (byte)(i >> 8);
            raw[i + 2] = (byte)(i >> 16);
            raw[i + 3] = 255;
        }

        string outPathBase = Path.Combine(outputDir, $"demo_raw_{width}x{height}.heic");

        long totalWritten = 0;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++)
        {
            if (countOnly)
            {
                totalWritten += enc.EncodeRawToCountingSink(raw, stride: width * 4, width: width, height: height, HeifEncoder.RawPixelFormat.Bgra32);
            }
            else
            {
                string outPath = unique ? Path.Combine(outputDir, $"demo_raw_{width}x{height}_{i + 1}.heic") : outPathBase;
                enc.EncodeRawToFile(raw, stride: width * 4, width: width, height: height, HeifEncoder.RawPixelFormat.Bgra32, outPath);
            }
        }
        sw.Stop();

        if (!quiet)
        {
            if (!countOnly)
            {
                Console.WriteLine("OK RAW:  " + outPathBase + (unique ? " (unique outputs)" : " (overwritten)"));
            }
            else
            {
                Console.WriteLine("Counted bytes: " + totalWritten);
            }
        }

        Console.WriteLine("Elapsed: " + sw.Elapsed);
        double per = n > 0 ? (sw.Elapsed.TotalMilliseconds / n) : 0;
        Console.WriteLine($"PerEncodeMs={per:F3}");
    }

    private static void RunAlphaDemo(string outputDir, int qp, HeifEncoder.Encoder encoder)
    {
        const int width = 256;
        const int height = 256;

        var raw = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                raw[i + 0] = 0;       // B
                raw[i + 1] = 255;     // G
                raw[i + 2] = 0;       // R
                raw[i + 3] = (byte)x; // A gradient
            }
        }

        string outPath = Path.Combine(outputDir, "demo_alpha_256x256.heic");
        using var enc = new HeifEncoder(qp: qp, encoder: encoder, tileWidth: null, tileHeight: null, tilingMode: HeifEncoder.TilingMode.Auto);
        using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            enc.EncodeRawToStreamWithAlpha(raw, stride: width * 4, width: width, height: height, HeifEncoder.RawPixelFormat.Bgra32, fs);
        }

        Console.WriteLine("OK Alpha: " + outPath);
    }

    private static void RunAlphaTiledDemo(string outputDir, int qp, HeifEncoder.Encoder encoder, int tileW, int tileH)
    {
        const int width = 4096;
        const int height = 4096;

        var raw = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                raw[i + 0] = 255;             // B
                raw[i + 1] = 0;               // G
                raw[i + 2] = 0;               // R
                raw[i + 3] = (byte)(x & 255); // A pattern
            }
        }

        string outPath = Path.Combine(outputDir, $"demo_alpha_tiled_{width}x{height}.heic");
        using var enc = new HeifEncoder(qp: qp, encoder: encoder, tileWidth: tileW, tileHeight: tileH, tilingMode: HeifEncoder.TilingMode.Force);
        using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            enc.EncodeRawToStreamWithAlpha(raw, stride: width * 4, width: width, height: height, HeifEncoder.RawPixelFormat.Bgra32, fs);
        }

        Console.WriteLine("OK AlphaTiled: " + outPath);
    }

    private static void RunAlphaPremulDemo(string outputDir, int qp, HeifEncoder.Encoder encoder)
    {
        const int width = 512;
        const int height = 512;

        var rawStraight = new byte[width * height * 4];
        var rawPremul = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte a = (byte)(x & 255);
                byte r = 255;
                byte g = 64;
                byte b = 0;

                int i = (y * width + x) * 4;

                // BGRA straight
                rawStraight[i + 0] = b;
                rawStraight[i + 1] = g;
                rawStraight[i + 2] = r;
                rawStraight[i + 3] = a;

                // BGRA premultiplied
                rawPremul[i + 0] = (byte)((b * a + 127) / 255);
                rawPremul[i + 1] = (byte)((g * a + 127) / 255);
                rawPremul[i + 2] = (byte)((r * a + 127) / 255);
                rawPremul[i + 3] = a;
            }
        }

        using var enc = new HeifEncoder(qp: qp, encoder: encoder, tileWidth: null, tileHeight: null, tilingMode: HeifEncoder.TilingMode.Auto);

        string outStraight = Path.Combine(outputDir, "demo_alpha_straight_512x512.heic");
        using (var fs = new FileStream(outStraight, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            enc.EncodeRawToStreamWithAlpha(rawStraight, stride: width * 4, width: width, height: height, HeifEncoder.RawPixelFormat.Bgra32, fs, premultipliedAlpha: false);
        }

        string outPremul = Path.Combine(outputDir, "demo_alpha_premul_512x512.heic");
        using (var fs = new FileStream(outPremul, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            enc.EncodeRawToStreamWithAlpha(rawPremul, stride: width * 4, width: width, height: height, HeifEncoder.RawPixelFormat.Bgra32, fs, premultipliedAlpha: true);
        }

        Console.WriteLine("OK AlphaStraight: " + outStraight);
        Console.WriteLine("OK AlphaPremul:   " + outPremul);
    }

    private static void RunAlphaTiledStressDemo(string outputDir, int qp, HeifEncoder.Encoder encoder, int width, int height, int tileW, int tileH)
    {
        Console.WriteLine($"Alpha tiled stress: {width}x{height}, tile={tileW}x{tileH}");

        var raw = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                raw[i + 0] = 0;
                raw[i + 1] = 0;
                raw[i + 2] = 255;
                raw[i + 3] = (byte)((x + y) & 255);
            }
        }

        string outPath = Path.Combine(outputDir, $"demo_alpha_tiled_stress_{width}x{height}.heic");
        using var enc = new HeifEncoder(qp: qp, encoder: encoder, tileWidth: tileW, tileHeight: tileH, tilingMode: HeifEncoder.TilingMode.Force);
        using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            enc.EncodeRawToStreamWithAlpha(raw, stride: width * 4, width: width, height: height, HeifEncoder.RawPixelFormat.Bgra32, fs, premultipliedAlpha: false);
        }

        Console.WriteLine("OK AlphaTiledStress: " + outPath);
    }

    private static bool HasFlag(string[] args, string name)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static string GetArg(string[] args, string name, string defaultValue)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return defaultValue;
    }

    private static int GetArgInt(string[] args, string name, int defaultValue)
    {
        var s = GetArg(args, name, "");
        if (string.IsNullOrWhiteSpace(s)) return defaultValue;
        return int.TryParse(s, out var v) ? v : defaultValue;
    }

    private static int? TryGetArgInt(string[] args, string name)
    {
        var s = GetArg(args, name, "");
        if (string.IsNullOrWhiteSpace(s)) return null;
        return int.TryParse(s, out var v) ? (int?)v : null;
    }

    private static int ParseTilingMode(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 1;
        s = s.Trim();
        if (string.Equals(s, "off", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "0", StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(s, "auto", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "1", StringComparison.OrdinalIgnoreCase)) return 1;
        if (string.Equals(s, "force", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "2", StringComparison.OrdinalIgnoreCase)) return 2;
        throw new ArgumentOutOfRangeException(nameof(s), "tile-mode 取值必须是 off|auto|force");
    }

    private static HeifEncoder.Encoder ParseEncoder(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return HeifEncoder.Encoder.Nvenc;
        s = s.Trim();
        if (string.Equals(s, "auto", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentOutOfRangeException(nameof(s), "不支持 encoder=auto；请使用 nvenc|qsv|amf。");
        if (string.Equals(s, "nvenc", StringComparison.OrdinalIgnoreCase)) return HeifEncoder.Encoder.Nvenc;
        if (string.Equals(s, "amf", StringComparison.OrdinalIgnoreCase)) return HeifEncoder.Encoder.Amf;
        if (string.Equals(s, "qsv", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "intel", StringComparison.OrdinalIgnoreCase)) return HeifEncoder.Encoder.IntelQsv;
        throw new ArgumentOutOfRangeException(nameof(s), "Unknown encoder: " + s);
    }

    //private static void RunSingleJpegDemo(HeifEncoderPool pool, string inputJpegPath, string outputDir)
    //{
    //    if (!File.Exists(inputJpegPath))
    //        throw new FileNotFoundException("Input JPEG not found", inputJpegPath);

    //    if (!TryGetJpegSize(inputJpegPath, out int w, out int h))
    //        throw new InvalidOperationException("Failed to read JPEG dimensions (SOF not found): " + inputJpegPath);

    //    var enc = pool.Rent(w, h);
    //    string outPath = Path.Combine(outputDir, Path.GetFileNameWithoutExtension(inputJpegPath) + ".heic");
    //    enc.EncodeJpegToFile(inputJpegPath, outPath);
    //    Console.WriteLine("OK JPEG: " + outPath + string.Format(" ({0}x{1})", w, h));
    //}

    //private static void RunJpegFolderDemo(HeifEncoderPool pool, string inputFolder, string outputDir)
    //{
    //    var files = Directory.GetFiles(inputFolder, "*.jpg");
    //    if (files.Length == 0)
    //        files = Directory.GetFiles(inputFolder, "*.jpeg");

    //    if (files.Length == 0)
    //        throw new InvalidOperationException("No .jpg/.jpeg files found in: " + inputFolder);

    //    foreach (var jpg in files)
    //    {
    //        if (!TryGetJpegSize(jpg, out int w, out int h))
    //        {
    //            Console.WriteLine("Skip (no SOF): " + jpg);
    //            continue;
    //        }

    //        var enc = pool.Rent(w, h);
    //        string outPath = Path.Combine(outputDir, Path.GetFileNameWithoutExtension(jpg) + ".heic");
    //        enc.EncodeJpegToFile(jpg, outPath);
    //        Console.WriteLine("OK JPEG: " + outPath + string.Format(" ({0}x{1})", w, h));
    //    }
    //}

    private static bool TryGetJpegSize(string path, out int width, out int height)
    {
        width = 0;
        height = 0;

        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            // JPEG starts with 0xFFD8
            if (ReadByte(fs) != 0xFF || ReadByte(fs) != 0xD8) return false;

            while (true)
            {
                int b;
                // Find marker (0xFF ..)
                do
                {
                    b = fs.ReadByte();
                    if (b < 0) return false;
                } while (b != 0xFF);

                // Skip fill bytes 0xFF
                int marker;
                do
                {
                    marker = fs.ReadByte();
                    if (marker < 0) return false;
                } while (marker == 0xFF);

                // Standalone markers without length
                if (marker == 0xD9 || marker == 0xDA) return false; // EOI or SOS before SOF
                if (marker >= 0xD0 && marker <= 0xD7) continue; // RST
                if (marker == 0x01) continue; // TEM

                int lenHi = fs.ReadByte();
                int lenLo = fs.ReadByte();
                if (lenHi < 0 || lenLo < 0) return false;
                int segLen = (lenHi << 8) | lenLo;
                if (segLen < 2) return false;

                // SOF0..SOF3, SOF5..SOF7, SOF9..SOF11, SOF13..SOF15
                bool isSof = (marker >= 0xC0 && marker <= 0xC3) || (marker >= 0xC5 && marker <= 0xC7) ||
                             (marker >= 0xC9 && marker <= 0xCB) || (marker >= 0xCD && marker <= 0xCF);

                if (isSof)
                {
                    // segment: [precision:1][height:2][width:2]...
                    ReadByte(fs); // precision
                    int hHi = ReadByte(fs);
                    int hLo = ReadByte(fs);
                    int wHi = ReadByte(fs);
                    int wLo = ReadByte(fs);
                    height = (hHi << 8) | hLo;
                    width = (wHi << 8) | wLo;
                    return width > 0 && height > 0;
                }

                // Skip the rest of this segment
                fs.Position += segLen - 2;
            }
        }
    }

    private static int ReadByte(Stream s)
    {
        int b = s.ReadByte();
        if (b < 0) throw new EndOfStreamException();
        return b;
    }
}
