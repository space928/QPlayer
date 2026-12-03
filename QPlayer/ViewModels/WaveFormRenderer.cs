using CommunityToolkit.Mvvm.ComponentModel;
using QPlayer.Models;
using QPlayer.SourceGenerator;
using QPlayer.Utilities;
//using Silk.NET.Direct3D11;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Windows;
using System.Windows.Interop;

namespace QPlayer.ViewModels;

public partial class WaveFormRenderer : ObservableObject
{
    [Reactive("PeakFile"), ChangesProp(nameof(FileName)), ChangesProp(nameof(WindowTitle)), SkipEqualityCheck]
    private PeakFile? PeakFile_Template
    {
        set
        {
            peakFile = value;
            startTime = 0;
            endTime = 1;
            InternalUpdate();
        }
        get => peakFile;
    }
    [Reactive, Readonly] private SoundCueViewModel soundCueViewModel;
    //[Reactive("WaveFormDrawing"), Readonly] private DrawingGroup drawingGroup;
    [Reactive("Width")]
    private double Width_Template
    {
        get => width;
        set { var prev = width; width = (int)value; if (prev != value) InternalUpdate(); }
    }
    [Reactive("Height")]
    private double Height_Template
    {
        get => height;
        set { var prev = height; height = (int)value; if (prev != value) InternalUpdate(); }
    }
    public (double width, double height) Size
    {
        get => (width, height);
        set
        {
            int widthI = (int)value.width;
            int heightI = (int)value.height;

            bool shouldUpdate = false;
            if (width != widthI)
            {
                width = widthI;
                shouldUpdate = true;
            }
            if (height != heightI)
            {
                height = heightI;
                shouldUpdate = true;
            }
            if (shouldUpdate)
                InternalUpdate();
        }
    }
    [Reactive("ViewStart")]
    private TimeSpan ViewStart_Template
    {
        get => TimeSpan.FromSeconds(startTime * (peakFile?.length ?? 0) / (double)(peakFile?.fs ?? 1));
        set { startTime = Math.Clamp(((float)value.TotalSeconds) / ((peakFile?.length ?? 0) / (float)(peakFile?.fs ?? 1)), 0, 1); InternalUpdate(); }
    }
    [Reactive("ViewEnd")]
    private TimeSpan ViewEnd_Template
    {
        get => TimeSpan.FromSeconds(endTime * (peakFile?.length ?? 0) / (double)(peakFile?.fs ?? 1));
        set { endTime = Math.Clamp(((float)value.TotalSeconds) / ((peakFile?.length ?? 0) / (float)(peakFile?.fs ?? 1)), 0, 1); InternalUpdate(); }
    }
    // This property exists for users which need to set both the start and end times at the same time without triggering two separate renders.
    [Reactive("ViewBounds"), ChangesProp(nameof(ViewStart)), ChangesProp(nameof(ViewEnd))]
    private (TimeSpan start, TimeSpan end) ViewBounds_Template
    {
        get
        {
            float len = (peakFile?.length ?? 0) / (float)(peakFile?.fs ?? 1);
            return (TimeSpan.FromSeconds(startTime * len), TimeSpan.FromSeconds(endTime * len));
        }
        set
        {
            float len = (peakFile?.length ?? 0) / (float)(peakFile?.fs ?? 1);
            startTime = Math.Clamp(((float)value.start.TotalSeconds) / len, 0, 1);
            endTime = Math.Clamp(((float)value.end.TotalSeconds) / len, 0, 1);
            InternalUpdate();
        }
    }
    public TimeSpan ViewSpan => TimeSpan.FromSeconds((endTime - startTime) * (peakFile?.length ?? 0) / (double)(peakFile?.fs ?? 1));
    public TimeSpan Duration => TimeSpan.FromSeconds((peakFile?.length ?? 0) / (double)(peakFile?.fs ?? 1));
    public string FileName => peakFile?.sourceName ?? string.Empty;
    public string WindowTitle => $"QPlayer – Waveform – {peakFile?.sourceName ?? string.Empty}";

    /// <summary>
    /// This is the name of a special property change notification which the view listens to so that it knows to
    /// propagate the correct width/height/cursors back to the renderer.
    /// </summary>
    internal const string OnVMUpdate = "OnVMUpdate";
    internal event Action? OnInvalidate;
    internal List<Point> PeakPoints => peakPoints;
    internal List<Point> RMSPoints => rmsPoints;
    internal bool UseGPU => false;

    private readonly List<Point> peakPoints = [];
    private readonly List<Point> rmsPoints = [];

    // WPF can be slow, especially with complex shapes, so we limit the maximum number of points displayed here;
    // This only really has an effect on the waveform popup (due to it's large width).
    private const int MAX_DISPLAYED_POINTS = 2000;
    // Lowering this lowers the amount of detail in the waveforms, which is good for performance.
    private const float WAVEFORM_DETAIL_FACTOR = 1f;

    private PeakFile? peakFile;
    private float startTime = 0;
    private float endTime = 1;
    private float width;
    private float height;
    private bool dirty = true;
    //private D3DImage? d3dImage;

    public WaveFormRenderer(SoundCueViewModel soundCue)
    { 
        /*using var ctx = drawingGroup.Open();
        ctx.DrawGeometry();*/

        SoundCueViewModel = soundCue;

        //WaveFormDrawing = new DrawingImage(drawingGroup);
        //CompositionTarget.Rendering += OnUIRender;
    }

    private void InternalUpdate()
    {
        OnPropertyChanged(nameof(ViewSpan));
        OnPropertyChanged(nameof(Duration));
        dirty = true;
        OnInvalidate?.Invoke();
    }

    public void Update()
    {
        OnPropertyChanged(OnVMUpdate);
        InternalUpdate();
    }

    internal bool Render()
    {
        if (!dirty || peakFile == null || peakFile.Value.peakDataPyramid == null)
            return false;
        dirty = false;

        if (peakFile.Value.stereo)
            RenderStereo();
        else
            RenderMono();

        //OnPropertyChanged(nameof(WaveFormDrawing));
        return true;
    }

    internal bool RenderGPU()
    {
        return false;
        /*if (!dirty || peakFile == null || peakFile.Value.peakDataPyramid == null)
            return false;
        dirty = false;

        d3dImage ??= new();

        if (peakFile.Value.stereo)
            RenderStereoGPU();
        else
            RenderMonoGPU();

        return true;*/
    }

    private void RenderMono()
    {
        float w = (float)width;
        float h = (float)height;

        // The origin of the coordinate system is top-left
        float viewSpan = endTime - startTime;
        // Find a pyramid with slightly fewer points than the width in pixels of the final waveform.
        float targetLength = Math.Min(w * WAVEFORM_DETAIL_FACTOR, MAX_DISPLAYED_POINTS) / viewSpan;
        var buff = peakFile!.Value.peakDataPyramid.LastOrDefault(
            x => x.samplesMono.Length <= targetLength,
            peakFile.Value.peakDataPyramid[0]);
        // A value between 0-1 where 1 indicates that we are close to using the full resolution of the pyramid, and 0 means we are close to the lower resolution
        float lodLerp = MathF.Max(0, (buff.samplesMono.Length * 2 - targetLength) / targetLength);
        int sampleStart = Math.Clamp((int)(buff.samplesMono.Length * startTime), 0, buff.samplesMono.Length - 1);
        int sampleEnd = Math.Clamp((int)(buff.samplesMono.Length * endTime), 0, buff.samplesMono.Length - 1);
        int sampleCount = sampleEnd - sampleStart;

        CollectionsMarshal.SetCount(peakPoints, sampleCount * 2 + 1);
        CollectionsMarshal.SetCount(rmsPoints, sampleCount * 2 + 1);

        int j = 0;
        float norm = 1 / (float)ushort.MaxValue;
        float xDist = 1 / (float)(sampleCount - 1);
        Vector2 prevPeakRms = default;
        Vector2 hVec = Vector2.Create(h * .5f);
        for (int i = sampleStart; i < sampleEnd + 1; i++)
        {
            float x = (j * w) * xDist;
            var sample = buff.samplesMono[i];
            // Unpack from 4 uint16 into a Vector4 of singles
            var sampleFloat = new Vector2(sample.peak, sample.rms);
            sampleFloat *= norm;

            var lerpPeak = MathF.Max(sampleFloat.X, prevPeakRms.X);
            var lerpRms = (sampleFloat.Y + prevPeakRms.Y) * 0.5f;
            var lerped = Lerp(sampleFloat, new Vector2(lerpPeak, lerpRms), lodLerp);
            prevPeakRms = sampleFloat;

            var peakRms = Vector2.SquareRoot(lerped) * hVec;

            peakPoints[j] = new(x, hVec.X - peakRms.X);
            peakPoints[^(j + 1)] = new(x, hVec.X + peakRms.X);
            rmsPoints[j] = new(x, hVec.X - peakRms.Y);
            rmsPoints[^(j + 1)] = new(x, hVec.X + peakRms.Y);
            j++;
        }

        peakPoints[sampleCount] = new(w, h * 0.5);
        rmsPoints[sampleCount] = new(w, h * 0.5);
    }

    private void RenderStereo()
    {
        float w = (float)width;
        float h = (float)height;

        // The origin of the coordinate system is top-left
        float viewSpan = endTime - startTime;
        // Find a pyramid with slightly fewer points than the width in pixels of the final waveform.
        float targetLength = Math.Min(w * WAVEFORM_DETAIL_FACTOR, MAX_DISPLAYED_POINTS) / viewSpan;
        var buff = peakFile!.Value.peakDataPyramid.LastOrDefault(
            x => x.samplesStereo.Length <= targetLength,
            peakFile.Value.peakDataPyramid[0]);
        // A value between 0-1 where 1 indicates that we are close to using the full resolution of the pyramid, and 0 means we are close to the lower resolution
        float lodLerp = MathF.Max(0, (buff.samplesStereo.Length * 2 - targetLength) / targetLength);
        nuint sampleStart = (nuint)Math.Clamp((int)(buff.samplesStereo.Length * startTime), 0, buff.samplesStereo.Length - 1);
        nuint sampleEnd = (nuint)Math.Clamp((int)(buff.samplesStereo.Length * endTime), 0, buff.samplesStereo.Length - 1);
        nuint sampleCount = sampleEnd - sampleStart;

        CollectionsMarshal.SetCount(peakPoints, (int)sampleCount * 2 + 1);
        CollectionsMarshal.SetCount(rmsPoints, (int)sampleCount * 2 + 1);
        int j = 0;
        float norm = 1 / (float)ushort.MaxValue;
        float xDist = 1 / (float)(sampleCount - 1);
        Vector4 prevPeakRms = default;
        Vector4 hVec = Vector4.Create(h * .5f);
        Vector4 hVec1 = hVec * Vector4.Create(-1, 1, -1, 1);
        var lodLerpVec4 = Vector4.Create(lodLerp);

        nuint i = unchecked(sampleStart);
        if (false && Avx2.IsSupported && Fma.IsSupported)
        {
            nuint size = (nuint)Vector256<Models.PeakFile.SampleStereo>.Count * 2;
            nuint vecEnd = unchecked((nuint)Math.Max((int)sampleEnd - ((int)size - 1), 0));
            var permImm = Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7);
            var shufImm = Vector256.Create(0, 1, 4, 5, 8, 9, 12, 13, /**/2, 3, 6, 7, 10, 11, 14, 15, /****/0, 1, 4, 5, 8, 9, 12, 13, /**/2, 3, 6, 7, 10, 11, 14, 15).AsByte();
            var shiftPermImm = Vector256.Create(0, 0, 1, 2, 3, 4, 5, 6);
            var halfVec = Vector256.Create(0.5f);
            var normVec = Vector256.Create(norm);
            var lodLerpVec = Vector256.Create(lodLerp);
            var h256Vec = Vector256.Create(h * .5f);
            var hm256Vec = Vector256.Create(-h * .5f);
            var jVecL = Vector256.Create(0d, 1d, 2d, 3d);
            var jVecH = Vector256.Create(4d, 5d, 6d, 7d);
            var wxDist = Vector256.Create((double)w * xDist);
            float prevMaxL = default;
            float prevMaxR = default;
            float prevRMSL = default;
            float prevRMSR = default;
            ref var packedBuff = ref MemoryMarshal.GetArrayDataReference(buff.samplesStereo);
            for (; i < vecEnd; i += size)
            {
                // We start with data packed as [pl0, pr0, rl0, rr0, pl1, pr1, rl1, rr1, pl2, pr2, rl2, rr2, pl3, pr3, rl3, rr3] 
                // and we need to end up with it in 4 vectors:
                //      [pl0, pl1, pl2, pl3] [pr3, pr2, pr1, pr0], [rl0, rl1, rl2, rl3], [rr3, rr2, rr1, rr0]
                // We'll start by permuting stuff in the integer domain to take greater advantage of parallelism
                var packedA = Vector256.LoadUnsafe(ref packedBuff, i); // [pl, pr, rl, rr, ... x4] [0, 1, 2, 3]
                var packedB = Vector256.LoadUnsafe(ref packedBuff, i + (nuint)Vector256<Models.PeakFile.SampleStereo>.Count);

                // Unpack and convert to floats
                // [pl0, pr0, rl0, rr0, pl1, pr1, rl1, rr1,    pl2, pr2, rl2, rr2, pl3, pr3, rl3, rr3] src
                // [pl0, pr0, pl1, pr1, pl2, pr2, pl3, pr3,    rl0, rr0, rl1, rr1, rl2, rr2, rl3, rr3] permute
                //  0         2         4         6            1         3         5         7
                // [pl0, pl1, pl2, pl3, pr0, pr1, pr2, pr3,    rl rl ... rr rr] shuffle A
                //  0    2    4    6    1    3    5    7
                // [pl4, pl5, pl6, pl7, pr4, pr5, pr6, pr7,    rl rl ... rr rr] shuffle B
                //  \----------------/  \----------------/     \----/ \---/ qwords
                // left  = unpacklow(a, b)  => [pl0 .. pl7,    rl0 .. rl7]
                // right = unpackhigh(a, b) => [pr0 .. pr7,    rr0 .. rr7]
                var unpackedA = Avx2.PermuteVar8x32(packedA.AsInt32(), permImm).AsByte();
                unpackedA = Avx2.Shuffle(unpackedA.AsByte(), shufImm);
                var unpackedB = Avx2.PermuteVar8x32(packedB.AsInt32(), permImm).AsByte();
                unpackedB = Avx2.Shuffle(unpackedB.AsByte(), shufImm);
                var left = Avx2.UnpackLow(unpackedA.AsInt64(), unpackedB.AsInt64());
                var right = Avx2.UnpackHigh(unpackedA.AsInt64(), unpackedB.AsInt64());
                var maxLInt = left.GetLower().AsUInt16();
                var maxRInt = right.GetLower().AsUInt16();
                var rmsLInt = left.GetUpper().AsUInt16();
                var rmsRInt = right.GetUpper().AsUInt16();
                var maxL = Avx2.ConvertToVector256Single(Avx2.ConvertToVector256Int32(maxLInt)) * normVec;
                var maxR = Avx2.ConvertToVector256Single(Avx2.ConvertToVector256Int32(maxRInt)) * normVec;
                var rmsL = Avx2.ConvertToVector256Single(Avx2.ConvertToVector256Int32(rmsLInt)) * normVec;
                var rmsR = Avx2.ConvertToVector256Single(Avx2.ConvertToVector256Int32(rmsRInt)) * normVec;

                // For the LOD system we need to interpolate between levels, here we estimate what the
                // previous LOD would be 
                // [pl0, pl1, pl2, ...]
                // [xx , pl0, pl1, ...]
                var prevMaxLVec = Avx2.PermuteVar8x32(maxL, shiftPermImm).WithElement(0, prevMaxL);
                var prevMaxRVec = Avx2.PermuteVar8x32(maxR, shiftPermImm).WithElement(0, prevMaxR);
                var lerpMaxL = Avx2.Max(maxL, prevMaxLVec);
                var lerpMaxR = Avx2.Max(maxR, prevMaxRVec);
                prevMaxL = maxL[7];
                prevMaxR = maxR[7];
                var prevRMSLVec = Avx2.PermuteVar8x32(rmsL, shiftPermImm).WithElement(0, prevRMSL);
                var prevRMSRVec = Avx2.PermuteVar8x32(rmsR, shiftPermImm).WithElement(0, prevRMSR);
                var lerpRMSL = (rmsL + prevRMSLVec) * halfVec;
                var lerpRMSR = (rmsR + prevRMSRVec) * halfVec;
                prevRMSL = rmsL[7];
                prevRMSR = rmsR[7];

                // b * t + a * (1 - t) = a - ta + tb = a + t * (b - a) where a = maxA; b = lerpMaxA; t = lodLerpVec
                lerpMaxL = Fma.MultiplyAdd(lodLerpVec, lerpMaxL - maxL, maxL);
                lerpMaxR = Fma.MultiplyAdd(lodLerpVec, lerpMaxR - maxR, maxR);
                lerpRMSL = Fma.MultiplyAdd(lodLerpVec, lerpRMSL - rmsL, rmsL);
                lerpRMSR = Fma.MultiplyAdd(lodLerpVec, lerpRMSR - rmsR, rmsR);

                // height +- height * sqrt(lerped)
                var maxLScaled = Fma.MultiplyAdd(Avx2.Sqrt(lerpMaxL), h256Vec, hm256Vec);
                var maxRScaled = Fma.MultiplyAdd(Avx2.Sqrt(lerpMaxR), h256Vec, h256Vec);
                var rmsLScaled = Fma.MultiplyAdd(Avx2.Sqrt(lerpRMSL), h256Vec, hm256Vec);
                var rmsRScaled = Fma.MultiplyAdd(Avx2.Sqrt(lerpRMSR), h256Vec, h256Vec);

                // x = (j * w) * xDist;
                var jVec = Vector256.Create((double)j);
                var xl = (jVecL + jVec) * w * xDist;
                var xh = (jVecH + jVec) * w * xDist;

                var maxLL = Avx2.ConvertToVector256Double(maxLScaled.GetLower());
                var maxLH = Avx2.ConvertToVector256Double(maxLScaled.GetUpper());
                var maxRL = Avx2.ConvertToVector256Double(maxRScaled.GetLower());
                var maxRH = Avx2.ConvertToVector256Double(maxRScaled.GetUpper());
                var rmsLL = Avx2.ConvertToVector256Double(rmsLScaled.GetLower());
                var rmsLH = Avx2.ConvertToVector256Double(rmsLScaled.GetUpper());
                var rmsRL = Avx2.ConvertToVector256Double(rmsRScaled.GetLower());
                var rmsRH = Avx2.ConvertToVector256Double(rmsRScaled.GetUpper());
                var maxPntsL = Avx.UnpackLow(xl, maxLL);
                var maxPntsH = Avx.UnpackHigh(xl, maxLL);
                
                j += (int)size;
            }
        }

        for (; i < sampleEnd + 1; i++)
        {
            float x = (j * w) * xDist;
            var sample = buff.samplesStereo[i];
            // Unpack from 4 uint16 into a Vector4 of singles
            var sampleVec = Vector64.Create(sample.data).AsUInt16();
            var sampleFloat = Vector128.ConvertToSingle(Vector128.Create(Vector64.WidenLower(sampleVec), Vector64.WidenUpper(sampleVec)).AsInt32()).AsVector4();
            sampleFloat *= norm;

            var lerpPeak = Vector4.Max(sampleFloat, prevPeakRms); //Vector64.Max(sampleFloat.AsVector128().GetLower(), prevPeakRms.AsVector128().GetLower());
            var lerpRms = (sampleFloat + prevPeakRms) * 0.5f;
            var lerp = lerpPeak.AsVector128().WithUpper(lerpRms.AsVector128().GetUpper());
            // b * t + a * (1 - t) = a - ta + tb = a + t * (b - a) where a = sampleFloat; b = lerp; t = lodLerp
            var lerped = Vector4.MultiplyAddEstimate(lodLerpVec4, lerp.AsVector4() - sampleFloat, sampleFloat);
            //var lerped = Lerp(sampleFloat, Vector128.Create(lerpPeak, lerpRms).AsVector4(), lodLerp);
            prevPeakRms = sampleFloat;

            var peakRms = hVec + Vector4.SquareRoot(lerped) * hVec1;

            peakPoints[j] = new(x, peakRms.X);
            peakPoints[^(j + 1)] = new(x, peakRms.Y);
            rmsPoints[j] = new(x, peakRms.Z);
            rmsPoints[^(j + 1)] = new(x, peakRms.W);
            j++;
        }

        peakPoints[(int)sampleCount] = new(w, h * 0.5);
        rmsPoints[(int)sampleCount] = new(w, h * 0.5);
    }

    private static Vector2 Lerp(Vector2 a, Vector2 b, float t)
    {
        return b * t + a * (1 - t);
    }

    private static Vector4 Lerp(Vector4 a, Vector4 b, float t)
    {
        return b * t + a * (1 - t);
    }

    /*private D3DImage InitD3DImage()
    {
        D3D11.CreateDefaultContext([]);
        new D3D11(null).CreateDevice


        var img = new D3DImage();
        img.SetBackBuffer(D3DResourceType.IDirect3DSurface9, );
        return img;
    }*/
}
