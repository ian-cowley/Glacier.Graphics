namespace Glacier.Graphics.Fuzz;

using System;
using System.Buffers.Binary;
using System.IO;
using Glacier.Graphics.Codecs.Jpeg;
using Glacier.Graphics.Codecs.Png;
using Glacier.Graphics.Codecs.Webp;
using Glacier.Graphics.Text;
using SharpFuzz;

internal static class Program
{
    private static readonly string[] s_targets = ["png", "jpeg", "webp", "woff"];

    private static int Main(string[] args)
    {
        string? target = Environment.GetEnvironmentVariable("GLACIER_FUZZ_TARGET");
        string? smokeDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--target" && i + 1 < args.Length)
            {
                target = args[++i];
            }
            else if (arg == "--smoke" && i + 1 < args.Length)
            {
                smokeDir = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"Unknown argument: {arg}");
                Console.Error.WriteLine($"Usage: Glacier.Graphics.Fuzz [--target <{string.Join('|', s_targets)}>] [--smoke <seedDir>]");
                return 2;
            }
        }

        target ??= null;
        if (string.IsNullOrEmpty(target) || Array.IndexOf(s_targets, target) < 0)
        {
            Console.Error.WriteLine($"Missing or unknown fuzz target '{target ?? "<null>"}'. Valid targets: {string.Join(", ", s_targets)}");
            return 2;
        }

        if (smokeDir is not null)
        {
            if (!Directory.Exists(smokeDir))
            {
                Console.Error.WriteLine($"Seed directory not found: {smokeDir}");
                return 2;
            }

            string[] seedFiles = Directory.GetFiles(smokeDir);
            Array.Sort(seedFiles, StringComparer.Ordinal);
            foreach (string seedFile in seedFiles)
            {
                byte[] bytes = File.ReadAllBytes(seedFile);
                RunTarget(target, bytes);
            }

            Console.WriteLine($"Smoke OK: {seedFiles.Length} seeds ({target})");
            return 0;
        }

        Fuzzer.LibFuzzer.Run(span => RunTarget(target, span));
        return 0;
    }

    private static void RunTarget(string target, ReadOnlySpan<byte> data)
    {
        switch (target)
        {
            case "png":
                try
                {
                    _ = PngDecoder.Decode(data);
                }
                catch (InvalidDataException) { }
                catch (FormatException) { }
                catch (EndOfStreamException) { }
                catch (NotSupportedException) { }
                break;

            case "jpeg":
                try
                {
                    _ = JpegDecoder.Decode(data);
                }
                catch (InvalidDataException) { }
                catch (FormatException) { }
                catch (EndOfStreamException) { }
                catch (NotSupportedException) { }
                break;

            case "webp":
                try
                {
                    _ = WebpDecoder.Decode(data);
                }
                catch (InvalidDataException) { }
                catch (FormatException) { }
                catch (EndOfStreamException) { }
                catch (NotSupportedException) { }
                break;

            case "woff":
                try
                {
                    byte[] owned = data.ToArray();
                    if (owned.Length >= 4)
                    {
                        uint magic = BinaryPrimitives.ReadUInt32BigEndian(owned.AsSpan(0, 4));
                        if (magic == 0x774F4646u)
                        {
                            _ = WoffDecoder.DecodeWoff1(owned);
                        }
                        else if (magic == 0x774F4632u)
                        {
                            _ = WoffDecoder.DecodeWoff2(owned);
                        }
                        else if ((owned[0] & 1) == 0)
                        {
                            _ = WoffDecoder.DecodeWoff1(owned);
                        }
                        else
                        {
                            _ = WoffDecoder.DecodeWoff2(owned);
                        }
                    }
                    else if (owned.Length > 0 && (owned[0] & 1) == 0)
                    {
                        _ = WoffDecoder.DecodeWoff1(owned);
                    }
                    else
                    {
                        _ = WoffDecoder.DecodeWoff2(owned);
                    }
                }
                catch (InvalidDataException) { }
                catch (FormatException) { }
                catch (EndOfStreamException) { }
                catch (NotSupportedException) { }
                break;

            default:
                throw new ArgumentException($"Unsupported fuzz target: {target}", nameof(target));
        }
    }
}
