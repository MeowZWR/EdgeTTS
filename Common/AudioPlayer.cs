using System.Diagnostics;
using System.Runtime.ExceptionServices;
using NAudio.Wave;

namespace EdgeTTS.Common;

public sealed class AudioPlayer : IDisposable, IAsyncDisposable
{
    private readonly AudioFileReader      audioFile;
    private          IWavePlayer          waveOut;
    private          TaskCompletionSource<Exception?> playbackStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private          int                  isDisposed;

    public AudioPlayer
    (
        string filePath,
        int    audioDeviceID = -1
    )
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Path is null or empty", nameof(filePath));

        if (!File.Exists(filePath))
            throw new FileNotFoundException("Audio file not found", filePath);

        audioFile = new AudioFileReader(filePath);

        if (audioDeviceID >= 0 && audioDeviceID < WaveOut.DeviceCount)
        {
            try
            {
                waveOut = new WaveOutEvent { DeviceNumber = audioDeviceID };
            }
            catch
            {
                try
                {
                    waveOut = new DirectSoundOut();
                }
                catch
                {
                    waveOut = new WaveOutEvent();
                }
            }
        }
        else
        {
            try
            {
                waveOut = new DirectSoundOut();
            }
            catch
            {
                waveOut = new WaveOutEvent();
            }
        }

        waveOut.PlaybackStopped += WaveOut_PlaybackStopped;
    }

    public bool IsPlaying => waveOut.PlaybackState == PlaybackState.Playing;

    public TimeSpan CurrentPosition => audioFile.CurrentTime;

    public TimeSpan Duration => audioFile.TotalTime;

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref isDisposed, 1) != 0)
            return;

        ReleaseOutput(waveOut);
        try
        {
            audioFile.Dispose();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"EdgeTTS failed to release the audio file: {ex}");
        }
        finally
        {
            playbackStopped.TrySetResult(null);
        }
    }

    private void WaveOut_PlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (ReferenceEquals(sender, waveOut))
            playbackStopped.TrySetResult(e.Exception);
    }

    private void ReleaseOutput(IWavePlayer output)
    {
        output.PlaybackStopped -= WaveOut_PlaybackStopped;
        StopOutput(output);
        try
        {
            output.Dispose();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"EdgeTTS failed to release {output.GetType().Name}: {ex}");
        }
    }

    public static async Task PlayAudioAsync
    (
        string            filePath,
        int               volume            = 100,
        int               audioDeviceID     = -1,
        CancellationToken cancellationToken = default
    )
    {
        await using var player = new AudioPlayer(filePath, audioDeviceID);
        await player.PlayAsync(volume, cancellationToken).ConfigureAwait(false);
    }

    public void Stop()
    {
        if (Volatile.Read(ref isDisposed) != 0)
            return;

        StopOutput(waveOut);
    }

    private void StopOutput(IWavePlayer output)
    {
        try
        {
            output.Stop();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"EdgeTTS failed to stop {output.GetType().Name}: {ex}");
        }
    }

    public Task PlayAsync
    (
        int               volume            = 100,
        CancellationToken cancellationToken = default
    )
    {
        ThrowIfDisposed();
        SetVolume(volume);
        return PlayInternalAsync(cancellationToken);
    }

    private void SetVolume
    (
        int volume
    )
    {
        var normalizedVolume = Math.Clamp(volume, 0, 100) / 100f;
        audioFile.Volume = normalizedVolume;
    }

    private async Task PlayInternalAsync
    (
        CancellationToken cancellationToken
    )
    {
        try
        {
            try
            {
                StartOutput(cancellationToken);
            }
            catch (Exception ex) when (waveOut is WaveOutEvent
                                       && ex is not OperationCanceledException
                                       && !cancellationToken.IsCancellationRequested)
            {
                Trace.TraceWarning($"EdgeTTS could not start WaveOut; trying default DirectSound: {ex}");
                var failedOutput = waveOut;
                waveOut = new DirectSoundOut();
                ReleaseOutput(failedOutput);
                playbackStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
                waveOut.PlaybackStopped += WaveOut_PlaybackStopped;
                audioFile.Position = 0;
                StartOutput(cancellationToken);
            }

            var playbackError = await playbackStopped.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (playbackError is not null)
                ExceptionDispatchInfo.Throw(playbackError);
        }
        finally
        {
            Stop();
        }
    }

    private void StartOutput(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        waveOut.Init(audioFile);
        cancellationToken.ThrowIfCancellationRequested();
        waveOut.Play();
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref isDisposed) != 0, typeof(AudioPlayer));
}
