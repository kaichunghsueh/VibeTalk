using NAudio.Wave;

namespace VoiceInput;

public sealed class Recorder : IDisposable
{
    private readonly WaveInEvent _input = new()
    {
        WaveFormat = new WaveFormat(LiveTranscriber.SampleRate, 16, 1),
        BufferMilliseconds = 50,
    };
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Recorder(Action<byte[]> onAudio)
    {
        _input.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded > 0) onAudio(e.Buffer[..e.BytesRecorded]);
        };
        _input.RecordingStopped += (_, e) =>
        {
            if (e.Exception is null) _stopped.TrySetResult();
            else _stopped.TrySetException(e.Exception);
        };
    }

    public void Start() => _input.StartRecording();

    public Task StopAsync()
    {
        _input.StopRecording();
        return _stopped.Task;
    }

    public void Dispose() => _input.Dispose();
}
