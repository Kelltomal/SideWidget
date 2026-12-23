using SideWidget.Infrastructure;
using SideWidget.Remote;

namespace SideWidget.App;

// One owner of persisted data and long-lived shared services, regardless of window count.
sealed class DesktopState : IDisposable
{
    public PersonalState Personal {get;}
    public LauncherService Launcher {get;}
    public DesktopCleanup Cleanup {get;}
    public FocusTimerService Timer {get;}
    public SideWidget.Core.PowerSchedule PowerSchedule {get;}=new();
    public CodexMonitorService Codex {get;}
    public CodexDesktopPresence CodexPresence {get;}=new();
    public AntigravityLimitsService Antigravity {get;}
    public AntigravityDesktopPresence AntigravityPresence {get;}=new();
    public CalendarService Calendar {get;}
    public WebsiteMonitorService Websites {get;}
    public SemaphoreSlim PowerExecution {get;}=new(1,1);
    public OnlineServices Online {get;}
    public GitHubConnection GitHub {get;}
    public LocalDictation LocalDictation {get;}
    public TranslationSpeech TranslationSpeech {get;}
    public AudioSpectrumService Spectrum {get;}=new();
    public AudioService Audio {get;}=new();
    public MediaService Media {get;}
    public TrackWaveformRecorder Waveforms {get;}
    public PhoneRemoteService? PhoneRemote {get;set;}
    public string? PhoneRemoteError {get;set;}
    public bool PhoneRemoteInitialized {get;set;}
    readonly CancellationTokenSource historyStop=new();
    public MusicHistory MusicHistory {get;}
    public YandexMusicBridge YandexMusic {get;}
    public DesktopState(string directory)
    {
        MusicHistory=new(directory);
        YandexMusic=new(directory, MusicHistory);
        Media=new(YandexMusic.LastSource) { CanControlNextMusic=()=>YandexMusic.CanControlNextMusic, NextMusicControl=YandexMusic.ControlNextMusic, NextMusicPlaying=YandexMusic.RememberNextMusic, LastMusicSource=()=>YandexMusic.LastSource, QueueFallback=YandexMusic.ReadPlayback, History=MusicHistory };
        Personal=new(directory);Launcher=new(Personal);Timer=new(Personal.Store);
        Codex=new(Personal.Store);
        Antigravity=new(Personal.Store);
        Calendar=new(Personal.Store);
        Websites=new(Personal.Store);
        Cleanup=new(Personal.Store,Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),path=>{
            try {return LauncherService.ReadShortcutTarget(path);}
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or SideWidget.Core.CommandFault or UnauthorizedAccessException) {return null;}
        },Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        LocalDictation=new(directory);
        TranslationSpeech=new(directory);
        var vault = new SecretVault(Path.Combine(directory,"secrets"));
        Online=new(Personal.Store,vault);
        GitHub=new(vault);
        var visualizer=Personal.Settings.Visualizer??new();
        Spectrum.SetEnabled(visualizer.Enabled);
        Waveforms=new(Media,Spectrum,visualizer);
        var token=historyStop.Token;
        _=Task.Run(()=>Media.WatchHistory(token));
    }
    public void Dispose(){historyStop.Cancel();historyStop.Dispose();Websites.Dispose();Codex.Dispose();PhoneRemote?.Dispose();YandexMusic.Dispose();Waveforms.Dispose();Spectrum.Dispose();Audio.Dispose();Media.Dispose();Online.Dispose();}
}
