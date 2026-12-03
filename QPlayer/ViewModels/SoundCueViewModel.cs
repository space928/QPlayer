using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NAudio.Wave;
using QPlayer.Audio;
using QPlayer.Models;
using QPlayer.SourceGenerator;
using QPlayer.Views;
using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Tasks;
using System.Timers;
using QAudioFileReader = QPlayer.Audio.QAudioFileReader;

namespace QPlayer.ViewModels;

[Model(typeof(SoundCue))]
[View(typeof(CueEditor))]
[Icon("IconSoundCue", typeof(ThemesV2.Icons))]
[DisplayName("Sound Cue")]
public partial class SoundCueViewModel : CueViewModel, IMediaCue
{
    [Reactive, ModelCustomBinding(nameof(VM2M_Path), null)] private string path = string.Empty;
    [Reactive, ChangesProp(nameof(Duration))] private TimeSpan startTime;
    [Reactive, ModelBindsTo(nameof(SoundCue.duration)), ChangesProp(nameof(Duration))] private TimeSpan playbackDuration = TimeSpan.Zero;
    public override TimeSpan Duration
    {
        get
        {
            if (LoopMode == LoopMode.LoopedInfinite)
                return TimeSpan.FromTicks(1);

            return (loopingAudioStream?.TotalTime ?? TimeSpan.Zero);
        }
    }
    public override TimeSpan PlaybackTime
    {
        get => IsAudioFileValid ? loopingAudioStream.CurrentTime : TimeSpan.Zero;
        set
        {
            if (IsAudioFileValid)
                loopingAudioStream.CurrentTime = value;
            base.PlaybackTime = value;
        }
    }
    public override string NamePreview => string.IsNullOrEmpty(Name) ? $"Sound: {fileNameShort}" : Name;
    public TimeSpan SamplePlaybackTime => IsAudioFileValid ? loopingAudioStream.SrcCurrentTime : TimeSpan.Zero;
    public TimeSpan SampleDuration => (loopingAudioStream?.SrcTotalTime ?? TimeSpan.Zero);
    [Reactive] private float volume;
    [Reactive] private float pan;
    [Reactive] private float fadeIn;
    [Reactive] private float fadeOut;
    [Reactive] private FadeType fadeType;

    [Reactive, Readonly, ModelSkip] private RelayCommand openMediaFileCommand;
    [Reactive("EQ"), Readonly] private EQViewModel eq;
    public WaveFormRenderer WaveForm => waveFormRenderer;

    private bool shouldSendRemoteStatus;
    private string? thisNodeName;
    private string fileNameShort = "NO MEDIA";
    private QAudioFileReader? audioFile;
    private LoopingSampleProvider? loopingAudioStream;
    private PanFadeInOutProvider? fadeInOutProvider;
    private FadingSampleProvider? volumeFadeProvider;
    //private readonly Timer audioProgressUpdater;
    private readonly WaveFormRenderer waveFormRenderer;

    public SoundCueViewModel(MainViewModel mainViewModel) : base(mainViewModel)
    {
        OpenMediaFileCommand = new(OpenMediaFileExecute);
        /*audioProgressUpdater = new Timer(50);
        audioProgressUpdater.Elapsed += AudioProgressUpdater_Elapsed;*/
        EQ = new(this);

        PropertyChanged += (o, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(Path):
                    var loaded = LoadMediaFiles();
                    try
                    {
                        fileNameShort = System.IO.Path.GetFileNameWithoutExtension(path);
                    }
                    finally
                    {
                        fileNameShort ??= "NO MEDIA";
                    }
                    OnPropertyChanged(nameof(NamePreview));
                    break;
                case nameof(Volume):
                    volumeFadeProvider?.Volume = MathF.Pow(10, Volume / 20f);
                    break;
                case nameof(Pan):
                    fadeInOutProvider?.Pan = Pan;
                    break;
                case nameof(StartTime):
                    if (loopingAudioStream != null)
                    {
                        loopingAudioStream.StartTime = StartTime;
                        loopingAudioStream.EndTime = PlaybackDuration + StartTime;
                    }
                    break;
                case nameof(PlaybackDuration):
                    loopingAudioStream?.EndTime = PlaybackDuration + StartTime;
                    break;
                case nameof(LoopMode):
                case nameof(LoopCount):
                    if (loopingAudioStream != null)
                    {
                        loopingAudioStream.Infinite = LoopMode == LoopMode.LoopedInfinite;
                        loopingAudioStream.Loops = LoopMode == LoopMode.OneShot ? 1 : LoopCount;
                        OnPropertyChanged(nameof(Duration));
                    }
                    break;
                case nameof(Duration):
                    OnPropertyChanged(nameof(SampleDuration));
                    OnPropertyChanged(nameof(PlaybackTime));
                    break;
                case nameof(PlaybackTime):
                    OnPropertyChanged(nameof(SamplePlaybackTime));
                    break;
            }
        };
        waveFormRenderer = new WaveFormRenderer(this);
    }

    /// <summary>
    /// Checks whether the current audio file is valid. This also checks that the underlying stream object still exists.
    /// </summary>
    [MemberNotNullWhen(true, nameof(audioFile))]
    [MemberNotNullWhen(true, nameof(loopingAudioStream))]
    private bool IsAudioFileValid
    {
        get
        {
            try { return (audioFile?.Position ?? -1) >= 0; } catch { return false; }
        }
    }

    public void Dispose()
    {
        UnloadMediaFiles();
    }

    public override bool InitResources()
    {
        if (!base.InitResources())
            return false;

        _ = LoadMediaFiles();

        return true;
    }

    public override bool FreeResources()
    {
        if (!base.FreeResources())
            return false;

        UnloadMediaFiles();

        return true;
    }

    public override void OnFocussed()
    {
        base.OnFocussed();

        WaveForm.Update();
    }

    public void OpenMediaFileExecute()
    {
        OpenFileDialog openFileDialog = new()
        {
            Multiselect = false,
            Title = "Open Media File",
            CheckFileExists = true,
            FileName = Path,
            Filter = "Supported Media (*.wav;*.mp3;*.ogg;*.flac;*.aif;*.aiff;*.wma)|*.wav;*.mp3;*.ogg;*.flac;*.aif;*.aiff;*.wma|All files (*.*)|*.*"
        };
        if (openFileDialog.ShowDialog() ?? false)
        {
            Path = openFileDialog.FileName;
        }
    }

    public override void Go()
    {
        var oldState = State; // We need to capture the old state here since the base function writes to it
        base.Go();
        if (IsRemoteControlling)
            return;
        if (oldState == CueState.Playing || oldState == CueState.PlayingLooped)
        {
            StopAudio();
            PlaybackTime = TimeSpan.Zero;
        }

        if (!IsAudioFileValid || fadeInOutProvider == null || volumeFadeProvider == null)
            return;

        // Cancel any active fades
        volumeFadeProvider.EndFade();

        // There are a few edge cases where this can happen (notably when starting a cue while it's in the delay state).
        if (mainViewModel.AudioPlaybackManager.IsPlaying(fadeInOutProvider))
            StopAudio();

        shouldSendRemoteStatus = mainViewModel.ProjectSettings.EnableRemoteControl
            && (string.IsNullOrEmpty(RemoteNode) || RemoteNode == mainViewModel.ProjectSettings.NodeName);
        thisNodeName = mainViewModel.ProjectSettings.NodeName;

        if (oldState != CueState.Paused)
        {
            loopingAudioStream.Reset();
            loopingAudioStream.StartTime = StartTime;
            loopingAudioStream.EndTime = StartTime + PlaybackDuration;
        }

        //var dbg_t = DateTime.Now;
        //MainViewModel.Log($"[Playback Debugging] Cue about to start! {dbg_t:HH:mm:ss.ffff} dt={(dbg_t-MainViewModel.dbg_cueStartTime)}");
        fadeInOutProvider.FadeInDuration = Math.Max((int)(FadeIn * fadeInOutProvider.WaveFormat.SampleRate), 5);
        fadeInOutProvider.FadeOutDuration = Math.Max((int)(FadeOut * fadeInOutProvider.WaveFormat.SampleRate), 5);
        fadeInOutProvider.FadeOutStartTime = (long)((Duration - TimeSpan.FromSeconds(FadeOut)).TotalSeconds * fadeInOutProvider.WaveFormat.SampleRate);
        fadeInOutProvider.FadeType = fadeType;
        volumeFadeProvider.Volume = MathF.Pow(10, Volume / 20f);
        mainViewModel.AudioPlaybackManager.PlaySound(fadeInOutProvider, (x) => Stop());
    }

    public override void Pause()
    {
        base.Pause();
        if (IsRemoteControlling || fadeInOutProvider == null || volumeFadeProvider == null)
            return;
        volumeFadeProvider.BeginFade(0, 5, onComplete: _ => mainViewModel.AudioPlaybackManager.StopSound(fadeInOutProvider), useSyncContext: false);
        OnPropertyChanged(nameof(PlaybackTime));
    }

    public override void Stop()
    {
        base.Stop();
        if (IsRemoteControlling)
            return;
        if (shouldSendRemoteStatus)
            mainViewModel.OSCManager.SendRemoteStatus(RemoteNode, FullQID, State);
        StopAudio();
        PlaybackTime = TimeSpan.Zero;
        loopingAudioStream?.EndTime = StartTime + PlaybackDuration;
    }

    /// <summary>
    /// Fades out the current playing sound.
    /// </summary>
    /// <param name="duration">The duration in seconds to fade over</param>
    /// <param name="fadeType">The type of fade to use</param>
    public override void FadeOutAndStop(float duration, FadeType? fadeType = null)
    {
        if (volumeFadeProvider == null)
            return;
        switch (State)
        {
            case CueState.Ready:
            case CueState.Paused:
                return;
            case CueState.PlayingLooped:
            case CueState.Playing:
                break;
            case CueState.Delay:
                Stop();
                break;
        }

        if (duration == 0)
        {
            Stop();
            return;
        }

        volumeFadeProvider.BeginFade(0, duration * 1000, fadeType ?? FadeType, FadeOut_Completed);
    }

    /// <summary>
    /// Fades this sound to the given volume in a given amount of time.
    /// </summary>
    /// <param name="volume">The volume to fade to</param>
    /// <param name="duration">The duration in seconds to fade over</param>
    /// <param name="fadeType">The type of fade to use</param>
    public void Fade(float volume, float duration, FadeType? fadeType = null)
    {
        if (volumeFadeProvider == null)
            return;
        switch (State)
        {
            case CueState.Ready:
            case CueState.Paused:
            case CueState.Delay:
                return;
            case CueState.PlayingLooped:
            case CueState.Playing:
                break;
        }

        if (duration == 0)
        {
            return;
        }

        volumeFadeProvider.BeginFade(volume, duration * 1000, fadeType ?? FadeType);
    }

    /// <summary>
    /// Continues playing past the end of the loop marker until the end of this cue. 
    /// Optionally, starts a fade out at the end of loop.
    /// </summary>
    /// <param name="fadeDuration">The length of the fadeout to start at the end of the 
    /// last loop. Specify <c>-1</c> to play without any fadeout, or <c>0</c> to instantly 
    /// stop the cue at the end of the loop.</param>
    /// <param name="fadeType">The type of fade to apply.</param>
    public override void DeVamp(Action? onDevampStart, float fadeDuration = -1, FadeType? fadeType = null)
    {
        if (loopingAudioStream == null || volumeFadeProvider == null)
            return;

        // Ask the looping provider to devamp, it gives us a callback from the audio thread at
        // the start of the de-vamp. As far as I can tell, it's safe to call these methods from 
        // the audio thread, but be wary if these methods get changed.
        if (fadeDuration == -1)
        {
            if (onDevampStart == null)
                loopingAudioStream.DeVamp(static () => { });
            else
                loopingAudioStream.DeVamp(() => dispatcher?.BeginInvoke(onDevampStart));//.Post(static action => ((Action)action!)(), onDevampStart));
        }
        else
        {
            loopingAudioStream.DeVamp(() => DeVampFade(onDevampStart, fadeDuration, fadeType));
        }
    }

    private void DeVampFade(Action? onDevampStart, float fadeDuration, FadeType? fadeType)
    {
        if (onDevampStart != null)
            dispatcher?.BeginInvoke(onDevampStart);
            //dispatcher?.Post(static action => ((Action)action!)(), onDevampStart);
        if (fadeDuration == 0)
        {
            if (dispatcher != null)
            {
                // Stop the audio instantly, this method should be safe to call in the audio thread
                StopAudio();
                // Dispatch a proper stop message for later
                dispatcher.BeginInvoke(Stop);
                //dispatcher.Post(static t => ((SoundCueViewModel)t!).Stop(), this);
                return;
            }

            Stop();
            return;
        }

        // There's fading to do, start a fade, again, this should all be safe in the audio thread.
        volumeFadeProvider!.BeginFade(0, fadeDuration * 1000, fadeType ?? FadeType, FadeOut_Completed);
    }

    protected internal override void UpdateUIStatus()
    {
        OnPropertyChanged(nameof(PlaybackTime));

        if (shouldSendRemoteStatus)
            mainViewModel.OSCManager.SendRemoteStatus(thisNodeName ?? string.Empty, FullQID, State,
                State != CueState.Ready ? (float)PlaybackTime.TotalSeconds : null);
    }

    private void FadeOut_Completed(bool completed)
    {
        if (completed)
            Stop();
    }

    /// <summary>
    /// Stops all playing audio, stops the timers, and rewinds the audioFile to it's start time.
    /// </summary>
    private void StopAudio()
    {
        if (!IsAudioFileValid || fadeInOutProvider == null)
            return;
        mainViewModel.AudioPlaybackManager.StopSound(fadeInOutProvider);
        audioFile?.ReleaseBuffers();
    }

    public void UnloadMediaFiles()
    {
        Stop();
        audioFile?.Dispose();
        audioFile = null;
        OnPropertyChanged(nameof(Duration));
    }
    
    public async Task<bool> LoadMediaFiles()
    {
        UnloadMediaFiles();

        var path = mainViewModel.ResolvePath(Path);
        // Empty paths should fail silently
        if (string.IsNullOrEmpty(path))
            return false;
        if (!File.Exists(path))
        {
            MainViewModel.Log($"Sound file does not exist! Path: '{path}'", MainViewModel.LogLevel.Warning);
            return false;
        }

        try
        {
            audioFile = new(path, AudioBufferingDispatcher.Default);
            // Hook up the different sample providers.
            loopingAudioStream = new(audioFile, LoopMode == LoopMode.LoopedInfinite, LoopMode != LoopMode.OneShot ? LoopCount : 1);
            // The EQ sample provider isn't compatible with the resampler (if the resampler comes after it in the chain)
            // Hence resampling must happen first.
            EQ.InputSampleProvider = mainViewModel.AudioPlaybackManager.ConvertToMixerFormat(loopingAudioStream);
            volumeFadeProvider = new(EQ.EQSampleProvider!, false);
            fadeInOutProvider = new(volumeFadeProvider, false);

            PlaybackTime = TimeSpan.Zero;

            OnPropertyChanged(nameof(Duration));

            var pk = await PeakFileWriter.LoadOrGeneratePeakFile(path);
            /*await Task.Run(async () =>
            {
                return await PeakFileWriter.LoadOrGeneratePeakFile(path);
            });*/

            // Make sure this happens on the UI thread...
            if (pk != null && pk.Value.fs != 0 && dispatcher != null)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    if (audioFile == null) // It's possible that the audio file has already been unloaded by now
                        return;
                    waveFormRenderer.PeakFile = pk;
                    audioFile.PeakFile = pk;
                    // A peak file contains the measured length of the audio file, which for compressed files will differ from the estimated length.
                    OnPropertyChanged(nameof(Duration));
                });
            }
            return pk != null && pk?.fs != 0; // basic sanity check that the peak file is valid.
        }
        catch (Exception ex)
        {
            MainViewModel.Log($"Error while loading audio file ({path}): \n" + ex, MainViewModel.LogLevel.Error);
        }
        return false;
    }

    private static void VM2M_Path(SoundCueViewModel vm, SoundCue m) => m.path = vm.MainViewModel.ResolvePath(vm.MainViewModel.ResolvePath(vm.Path), false) ?? vm.Path;
}
