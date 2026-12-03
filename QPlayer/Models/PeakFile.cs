using QPlayer.Audio;
using QPlayer.Utilities;
using QPlayer.ViewModels;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace QPlayer.Models;

/// <summary>
/// Stores a compact representation of the audio peaks in an audio file for faster waveform rendering.
/// </summary>
[Serializable]
public struct PeakFile
{
    public const uint FILE_MAGIC = ((byte)'Q') + ((byte)'P' << 8) + ((byte)'e' << 16) + ((byte)'k' << 24);
    public const int FILE_VERSION = 6_2;
    public const string FILE_EXTENSION = ".qpek";

    /// <summary>
    /// The reduction factor of the highest resolution pyramid.
    /// </summary>
    public const int MIN_REDUCTION = 32;
    /// <summary>
    /// The number of bits to shift the reduction factor by between each pyramid.
    /// </summary>
    //public const int REDUCTION_STEP = 1;
    /// <summary>
    /// The minimum number of samples in a pyramid.
    /// </summary>
    public const int MIN_SAMPLES = 64;
    /// <summary>
    /// Every N samples, we store the position in bytes into the file stream for efficient seeking. This is always a power of 2.
    /// </summary>
    public const int SAMPLE_POS_INCREMENT = 1024;

    // Metadata
    public uint fileMagic;
    public int fileVersion;
    public long sourceFileLength;
    public DateTime sourceDate;
    public int sourceNameLength;
    public string sourceName;

    // Peak data
    public int fs;  // Sample rate
    public long length;  // The total number of uncompressed mono samples in the source file
    public bool stereo;
    public PeakData[] peakDataPyramid;
    public float peak;

    // File seeking helpers
    public int samplePosIncrement;
    public long[] samplePosToBytePos;

    [StructLayout(LayoutKind.Explicit, Size = 4)]
    public struct SampleMono(ushort peak, ushort rms)
    {
        [FieldOffset(0)] public ushort peak = peak;
        [FieldOffset(2)] public ushort rms = rms;

        [FieldOffset(0)] public uint data;
    }

    [StructLayout(LayoutKind.Explicit, Size = 8)]
    public struct SampleStereo(ushort peakL, ushort peakR, ushort rmsL, ushort rmsR)
    {
        [FieldOffset(0)] public ushort peakL = peakL;
        [FieldOffset(2)] public ushort peakR = peakR;
        [FieldOffset(4)] public ushort rmsL = rmsL;
        [FieldOffset(6)] public ushort rmsR = rmsR;

        [FieldOffset(0)] public ulong data;
    }

    //[StructLayout(LayoutKind.Explicit)]
    public struct PeakData
    {
        // How many samples each of the actual samples each sample at this level summarises
        public int reductionFactor;
        public SampleMono[] samplesMono;
        public SampleStereo[] samplesStereo;
    }
}

internal static class PeakFileReader
{
    /// <summary>
    /// Reads and validates the metadata portion of a <see cref="PeakFile"/>.
    /// 
    /// This method does not close the stream once complete!
    /// </summary>
    /// <param name="stream">The binary stream to parse</param>
    /// <returns>A new <see cref="PeakFile"/> instance parsed from the stream.</returns>
    /// <exception cref="FormatException"></exception>
    public static PeakFile ReadMetadata(Stream stream)
    {
        var peak = new PeakFile();
        try
        {
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

            peak.fileMagic = reader.ReadUInt32();
            if (peak.fileMagic != PeakFile.FILE_MAGIC)
                throw new MalformedException($"Peak file is corrupt! " +
                    $"Peak file magic = 0x{peak.fileMagic:X8}, expected file magic = 0x{PeakFile.FILE_MAGIC:X8}");

            peak.fileVersion = reader.ReadInt32();
            if (peak.fileVersion != PeakFile.FILE_VERSION)
                throw new InvalidVersionException($"Peak file version does not match application version! " +
                    $"Peak file version = {peak.fileVersion}, expected version = {PeakFile.FILE_VERSION}!");

            peak.sourceFileLength = reader.ReadInt64();
            peak.sourceDate = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
            peak.sourceNameLength = reader.ReadInt32();
            Span<char> sourceName = stackalloc char[peak.sourceNameLength];
            for (int i = 0; i < peak.sourceNameLength; i++)
                sourceName[i] = reader.ReadChar();
            peak.sourceName = sourceName.ToString();
        }
        catch (MalformedException)
        {
            throw;
        }
        catch (InvalidVersionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new MalformedException("Error while decoding peak file metadata!", ex);
        }

        return peak;
    }

    /// <summary>
    /// Reads and validates <see cref="PeakFile"/> from a stream.
    /// </summary>
    /// <param name="stream">The binary stream to parse</param>
    /// <returns>A new <see cref="PeakFile"/> instance parsed from the stream.</returns>
    public static PeakFile ReadPeakFile(Stream stream)
    {
        var peak = ReadMetadata(stream);

        using BinaryReader reader = new(stream);
        peak.fs = reader.ReadInt32();
        peak.length = reader.ReadInt64();
        peak.stereo = reader.ReadBoolean();

        if (peak.fs < 100 || peak.fs > 1000000)
            throw new MalformedException($"Peak file is corrupt! " +
                    $"Peak file sample rate is outside of a reasonable range = {peak.fs}");

        peak.samplePosIncrement = reader.ReadInt32();

        using BrotliStream br = new(stream, CompressionMode.Decompress);
        using BinaryReader compressedReader = new(br);

        peak.peakDataPyramid = new PeakFile.PeakData[compressedReader.ReadInt32()];
        for (int i = 0; i < peak.peakDataPyramid.Length; i++)
        {
            var pyramid = new PeakFile.PeakData();
            pyramid.reductionFactor = compressedReader.ReadInt32();
            if (peak.stereo)
            {
                pyramid.samplesStereo = new PeakFile.SampleStereo[compressedReader.ReadInt64()];
                compressedReader.ReadExactly(MemoryMarshal.AsBytes(pyramid.samplesStereo.AsSpan()));
            }
            else
            {
                pyramid.samplesMono = new PeakFile.SampleMono[compressedReader.ReadInt64()];
                compressedReader.ReadExactly(MemoryMarshal.AsBytes(pyramid.samplesMono.AsSpan()));
            }
            peak.peakDataPyramid[i] = pyramid;
        }

        peak.peak = compressedReader.ReadSingle();

        peak.samplePosToBytePos = new long[compressedReader.ReadInt32()];
        long sum = 0;
        for (int i = 0; i < peak.samplePosToBytePos.Length; i++)
        {
            // Delta coding, since this is a monotonically increasing value starting at 0
            peak.samplePosToBytePos[i] = sum += compressedReader.ReadInt64();
        }

        return peak;
    }

    /// <summary>
    /// Reads and validates <see cref="PeakFile"/> from a stream.
    /// </summary>
    /// <param name="stream">The binary stream to parse</param>
    /// <returns>A new <see cref="PeakFile"/> instance parsed from the stream.</returns>
    /// <exception cref="Exception"></exception>
    public static async Task<PeakFile> ReadPeakFile(string path)
    {
        return await Task.Run(() =>
        {
            using var f = File.OpenRead(path);
            return ReadPeakFile(f);
        });
    }
}

internal static class PeakFileWriter
{
    private static readonly Dictionary<string, Task<PeakFile?>> peakFileJobs = [];
    private static readonly Lock peakFileDictJobLock = new();

    /// <summary>
    /// Loads a <see cref="PeakFile"/> for the given audio file if it's valid, otherwise generates a 
    /// new <see cref="PeakFile"/> for an audio file if needed. 
    /// </summary>
    /// <param name="path">The path of the audio to process</param>
    /// <returns>The loaded or generated <see cref="PeakFile"/></returns>
    public static async Task<PeakFile?> LoadOrGeneratePeakFile(string path)
    {
        string peakFilePath = Path.ChangeExtension(path, PeakFile.FILE_EXTENSION);
        // Check if we actually need to write a new peak file
        if (await CheckForExistingPeakFile(path))
        {
            try
            {
                using var f = File.OpenRead(peakFilePath);
                return PeakFileReader.ReadPeakFile(f);
            }
            catch (Exception ex)
            {
                MainViewModel.Log($"Exception encountered while reading peak file '{path}', it will be regenerated:\n" + ex.Message,
                    MainViewModel.LogLevel.Warning);
            }
            //return null;
        }

        Task<PeakFile?>? job;
        lock (peakFileDictJobLock)
        {
            if (!peakFileJobs.TryGetValue(path, out job))
            {
                job = Task.Run(async () =>
                {
                    var res = await GeneratePeakFileJob(path, peakFilePath);
                    lock (peakFileDictJobLock)
                    {
                        peakFileJobs.Remove(path);
                    }
                    return res;
                });
                peakFileJobs.TryAdd(path, job);
            }
        }

        return await job;

        static async Task<PeakFile?> GeneratePeakFileJob(string path, string peakFilePath)
        {
            try
            {
                Stopwatch sw = new();
                sw.Start();
                var peakFile = await Task.Run(() => GeneratePeakFile(path));
                MainViewModel.Log($"Generated peak file for '{Path.GetFileName(path)}' in {sw.Elapsed:mm\\:ss\\.fff}", MainViewModel.LogLevel.Debug);

                sw.Restart();
                using var f = File.Open(peakFilePath, FileMode.Create, FileAccess.Write);
                await Task.Run(() => WritePeakFile(peakFile, f));
                MainViewModel.Log($"   wrote peak file for '{Path.GetFileName(path)}' in {sw.Elapsed:mm\\:ss\\.fff}", MainViewModel.LogLevel.Debug);

                return peakFile;
            }
            catch (Exception ex)
            {
                MainViewModel.Log($"Exception encountered while generating peak file for '{Path.GetFileName(path)}':\n" + ex.Message,
                    MainViewModel.LogLevel.Error);
            }
            return null;
        }
    }

    private static async Task<bool> CheckForExistingPeakFile(string path)
    {
        if (!File.Exists(path))
            return false;
        string peakPath = Path.ChangeExtension(path, PeakFile.FILE_EXTENSION);
        if (!File.Exists(peakPath))
            return false;

        try
        {
            using var f = File.OpenRead(peakPath);
            var peakMeta = await Task.Run(() => PeakFileReader.ReadMetadata(f));
            var fileInfo = new FileInfo(path);

            if (peakMeta.sourceName != fileInfo.Name)
                throw new Exception("Peak file name doesn't match audio file name!");
            if (peakMeta.sourceDate != (fileInfo.CreationTimeUtc > fileInfo.LastWriteTimeUtc ? fileInfo.CreationTimeUtc : fileInfo.LastWriteTimeUtc))
                throw new Exception("Peak file date doesn't match audio file date!");
            if (peakMeta.sourceFileLength != fileInfo.Length)
                throw new Exception("Peak file doesn't match");
        }
        catch (InvalidVersionException ex)
        {
            MainViewModel.Log($"Peak file '{peakPath}' is incompatible with this version, it will be regenerated:\n" + ex.Message,
                MainViewModel.LogLevel.Info);
            return false;
        }
        catch (MalformedException ex)
        {
            MainViewModel.Log($"Exception encountered while reading peak file '{peakPath}', it will be regenerated:\n" + ex.Message,
                MainViewModel.LogLevel.Warning);
            return false;
        }
        catch (Exception ex)
        {
            MainViewModel.Log($"Peak file for '{path}' was invalid, it will be regenerated:\n" + ex,
                MainViewModel.LogLevel.Debug);
            return false;
        }

        return true;
    }

    private static PeakFile GeneratePeakFile(string path)
    {
        var peakFile = new PeakFile();

        // Load source file
        var sourceInfo = new FileInfo(path);
        using var sourceAudio = new QAudioFileReader(path);

        // Generate metadata...
        peakFile.fileMagic = PeakFile.FILE_MAGIC;
        peakFile.fileVersion = PeakFile.FILE_VERSION;

        peakFile.sourceFileLength = sourceInfo.Length;
        peakFile.sourceDate = (sourceInfo.CreationTimeUtc > sourceInfo.LastWriteTimeUtc ? sourceInfo.CreationTimeUtc : sourceInfo.LastWriteTimeUtc);
        peakFile.sourceNameLength = sourceInfo.Name.Length;
        peakFile.sourceName = sourceInfo.Name;

        peakFile.fs = sourceAudio.WaveFormat.SampleRate;
        peakFile.samplePosIncrement = PeakFile.SAMPLE_POS_INCREMENT;
        peakFile.stereo = sourceAudio.WaveFormat.Channels == 2;

        // Generate peak data
        using TemporaryList<PeakFile.PeakData> pyramids = [];

        // Generate the peaks for the first pyramid from the audio file
        if (sourceAudio.WaveFormat.Channels == 2)
            CreatePyramidStereo(sourceAudio, ref peakFile);
        else
            CreatePyramidMono(sourceAudio, ref peakFile);

        return peakFile;

        static void CreatePyramidStereo(QAudioFileReader sourceAudio, ref PeakFile peakFile)
        {
            using TemporaryList<PeakFile.PeakData> pyramids = [];

            // Generate initial pyramid from file
            {
                using TemporaryList<long> filePositions = [];
                using TemporaryList<PeakFile.SampleStereo> samples = [];

                float[] sourceBuffer = new float[sourceAudio.WaveFormat.Channels * 4 * PeakFile.MIN_REDUCTION];
                int samplesPerSample = sourceBuffer.Length;
                PeakFile.PeakData pyramid = new();
                pyramid.reductionFactor = PeakFile.MIN_REDUCTION;
                int filePosSamplesRead = 0;
                float maxPeak = 0;

                do
                {
                    // Read a number of samples to average together
                    int read = 0;
                    do
                    {
                        int toRead = samplesPerSample - read;
                        toRead = Math.Min(toRead, PeakFile.SAMPLE_POS_INCREMENT - filePosSamplesRead);

                        int lastRead = sourceAudio.Read(sourceBuffer, read, toRead, true);
                        read += lastRead;
                        // Update the filePositions list
                        filePosSamplesRead += lastRead;
                        if (filePosSamplesRead == PeakFile.SAMPLE_POS_INCREMENT)
                        {
                            filePosSamplesRead = 0;
                            filePositions.Add(sourceAudio.Position);
                        }
                        if (lastRead == 0)
                            break;
                    } while (read < samplesPerSample);
                    peakFile.length += read;
                    // TODO: Handle the end of the file not being processed here
                    if (read < samplesPerSample)
                        break;

                    // Compute the peak and rms of the samples
                    VectorExtensions.ComputePeakRMSStereo(sourceBuffer, out var max, out var rms);
                    maxPeak = MathF.Max(maxPeak, MathF.Max(max[0], max[1]));
                    max *= ushort.MaxValue;
                    rms *= ushort.MaxValue;
                    ushort peakL = (ushort)max[0];
                    ushort peakR = (ushort)max[1];
                    ushort rmsL = (ushort)rms[0];
                    ushort rmsR = (ushort)rms[1];

                    samples.Add(new PeakFile.SampleStereo(peakL, peakR, rmsL, rmsR));
                } while (true);

                pyramid.samplesStereo = samples.ToArray();

                peakFile.length /= sourceAudio.WaveFormat.Channels;
                peakFile.samplePosToBytePos = filePositions.ToArray();
                peakFile.peak = maxPeak;

                pyramids.Add(pyramid);
            }

            // Reduce the pyramid
            {
                int currReduction = PeakFile.MIN_REDUCTION << 1;

                do
                {
                    var lastPyramid = pyramids[^1].samplesStereo;
                    PeakFile.PeakData pyramid = new();
                    pyramid.reductionFactor = currReduction;
                    pyramid.samplesStereo = new PeakFile.SampleStereo[lastPyramid.Length >> 1];

                    VectorExtensions.ReducePeakRMSStereo(pyramids[^1].samplesStereo, pyramid.samplesStereo);

                    currReduction <<= 1;
                    if (pyramid.samplesStereo.Length >= PeakFile.MIN_SAMPLES)
                        pyramids.Add(pyramid);
                    else
                        break;
                } while (true);

                peakFile.peakDataPyramid = pyramids.Reverse().ToArray();
            }
        }

        static void CreatePyramidMono(QAudioFileReader sourceAudio, ref PeakFile peakFile)
        {
            using TemporaryList<PeakFile.PeakData> pyramids = [];

            // Generate initial pyramid from file
            {
                using TemporaryList<long> filePositions = [];
                using TemporaryList<PeakFile.SampleMono> samples = [];

                float[] sourceBuffer = new float[sourceAudio.WaveFormat.Channels * 4 * PeakFile.MIN_REDUCTION];
                int samplesPerSample = sourceBuffer.Length;
                PeakFile.PeakData pyramid = new();
                pyramid.reductionFactor = PeakFile.MIN_REDUCTION;
                int filePosSamplesRead = 0;
                float maxPeak = 0;

                do
                {
                    // Read a number of samples to average together
                    int read = 0;
                    do
                    {
                        int toRead = samplesPerSample - read;
                        toRead = Math.Min(toRead, PeakFile.SAMPLE_POS_INCREMENT - filePosSamplesRead);

                        int lastRead = sourceAudio.Read(sourceBuffer, read, toRead, true);
                        read += lastRead;
                        // Update the filePositions list
                        filePosSamplesRead += lastRead;
                        if (filePosSamplesRead == PeakFile.SAMPLE_POS_INCREMENT)
                        {
                            filePosSamplesRead = 0;
                            filePositions.Add(sourceAudio.Position);
                        }
                        if (lastRead == 0)
                            break;
                    } while (read < samplesPerSample);
                    peakFile.length += read;
                    if (read < samplesPerSample)
                        break;

                    // Compute the peak and rms of the samples
                    VectorExtensions.ComputePeakRMSMono(sourceBuffer, out var max, out var rmsFloat);
                    ushort peak = (ushort)(max * ushort.MaxValue);
                    ushort rms = (ushort)(rmsFloat * ushort.MaxValue);

                    maxPeak = MathF.Max(maxPeak, max);

                    samples.Add(new PeakFile.SampleMono(peak, rms));
                } while (true);

                pyramid.samplesMono = samples.ToArray();

                peakFile.length /= sourceAudio.WaveFormat.Channels;
                peakFile.samplePosToBytePos = filePositions.ToArray();
                peakFile.peak = maxPeak;

                pyramids.Add(pyramid);
            }

            // Reduce the pyramid
            {
                int currReduction = PeakFile.MIN_REDUCTION << 1;
                int samplesPerSample = 0;
                do
                {
                    var lastPyramid = pyramids[^1].samplesMono;
                    PeakFile.PeakData pyramid = new();
                    var samples = new TemporaryList<PeakFile.SampleMono>(lastPyramid.Length >> 1);
                    pyramid.reductionFactor = currReduction;
                    samplesPerSample = 2;

                    int i = 0;
                    do
                    {
                        float max = 0;
                        float sqrSum = 0;
                        int y = 0;
                        for (y = 0; y < samplesPerSample && i < lastPyramid.Length; y++, i++)
                        {
                            float p = lastPyramid[i].peak * (1 / (float)ushort.MaxValue);
                            float r = lastPyramid[i].rms * (1 / (float)ushort.MaxValue);
                            max = Math.Max(p, max);
                            sqrSum += r * r;
                        }
                        ushort peak = (ushort)(max * ushort.MaxValue);
                        ushort rms = (ushort)(Math.Sqrt(sqrSum / y) * ushort.MaxValue);
                        samples.Add(new PeakFile.SampleMono(peak, rms));
                    } while (i < lastPyramid.Length);

                    currReduction <<= 1;
                    pyramid.samplesMono = samples.ToArray();
                    if (pyramid.samplesMono.Length >= PeakFile.MIN_SAMPLES)
                        pyramids.Add(pyramid);
                    else
                        break;
                } while (true);

                peakFile.peakDataPyramid = pyramids.Reverse().ToArray();
            }
        }
    }

    private static void WritePeakFile(PeakFile peakFile, Stream stream)
    {
        using BinaryWriter writer = new(stream, Encoding.UTF8);

        writer.Write(peakFile.fileMagic);
        writer.Write(peakFile.fileVersion);

        writer.Write(peakFile.sourceFileLength);
        writer.Write(peakFile.sourceDate.Ticks);
        writer.Write(peakFile.sourceName.Length);
        writer.Write(new ReadOnlySpan<char>(peakFile.sourceName.ToCharArray()));

        writer.Write(peakFile.fs);
        writer.Write(peakFile.length);
        writer.Write(peakFile.stereo);

        writer.Write(peakFile.samplePosIncrement);

        using (BrotliStream br = new(stream, CompressionLevel.Optimal, true))
        using (BinaryWriter compressedWriter = new(br, Encoding.UTF8, true))
        {
            compressedWriter.Write(peakFile.peakDataPyramid.Length);
            for (int i = 0; i < peakFile.peakDataPyramid.Length; i++)
            {
                var pyramid = peakFile.peakDataPyramid[i];
                compressedWriter.Write(pyramid.reductionFactor);
                if (peakFile.stereo)
                {
                    compressedWriter.Write(pyramid.samplesStereo.LongLength);
                    compressedWriter.Write(MemoryMarshal.AsBytes(pyramid.samplesStereo));
                }
                else
                {
                    compressedWriter.Write(pyramid.samplesMono.LongLength);
                    compressedWriter.Write(MemoryMarshal.AsBytes(pyramid.samplesMono));
                }
            }

            compressedWriter.Write(peakFile.peak);

            compressedWriter.Write(peakFile.samplePosToBytePos.Length);
            long lastSamplePos = 0;
            for (int i = 0; i < peakFile.samplePosToBytePos.Length; i++)
            {
                // Delta coding, since this is a monotonically increasing value starting at 0
                long v = peakFile.samplePosToBytePos[i];
                compressedWriter.Write(v - lastSamplePos);
                lastSamplePos = v;
            }
        }

        writer.Write("\n\nThis is a QPlayer peak file used to accelerate waveform rendering.\n" +
            "https://github.com/space928/QPlayer\n\n<3");
    }
}

/// <summary>
/// The exception thrown when a file of an incompatible version is loaded.
/// </summary>
public class InvalidVersionException : Exception
{
    public InvalidVersionException() : base() { }
    public InvalidVersionException(string? message) : base(message) { }
    public InvalidVersionException(string? message, Exception? innerException) : base(message, innerException) { }
}

/// <summary>
/// The exception thrown when a file could not be loaded due to it being corrupt.
/// </summary>
public class MalformedException : Exception
{
    public MalformedException() : base() { }
    public MalformedException(string? message) : base(message) { }
    public MalformedException(string? message, Exception? innerException) : base(message, innerException) { }
}
