using Android.Content;
using Android.Media;
using Android.OS;
using Android.Speech;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Kuttab.Android.Services;

/// <summary>
/// Wraps Android SpeechRecognizer for continuous Arabic speech recognition with partial results.
/// </summary>
public class SpeechRecognitionService : Java.Lang.Object, IRecognitionListener, IDisposable
{
    private readonly Context _context;
    private SpeechRecognizer? _speechRecognizer;
    private bool _isListening;
    private bool _shouldRestart;
    private bool _recreateRecognizer;
    // Android 13+: one continuous session that reports segments, so pauses don't
    // stop the microphone. Turned off if the recognizer rejects it.
    private bool _useSegmentedSession = OperatingSystem.IsAndroidVersionAtLeast(33);
    private bool _heardInSession;
    private bool _segmentEnded;
    private string _lastPartialText = "";
    private const int RESTART_DELAY_MS = 50;
    private string _languageCode = "ar";
    private int _consecutiveErrors = 0;
    private const int MAX_CONSECUTIVE_ERRORS = 15;

    public bool IsListening => _isListening;

    public event EventHandler<string>? PartialResultReceived;
    public event EventHandler<string>? FinalResultReceived;
    public event EventHandler<string>? ErrorOccurred;
    public event EventHandler? ListeningStarted;
    public event EventHandler? ListeningStopped;
    public event EventHandler? SpeechEngineNotAvailable;

    public SpeechRecognitionService(Context context)
    {
        _context = context;
    }

    public bool IsSpeechRecognitionAvailable()
    {
        return SpeechRecognizer.IsRecognitionAvailable(_context);
    }

    public void SetLanguage(string languageCode)
    {
        _languageCode = languageCode;
    }

    public void StartListening()
    {
        if (_isListening) return;

        try
        {
            // Mute the music/notification stream to suppress beep sounds
            MuteBeepSound(true);

            // Reuse the recognizer between segments: destroying it on every restart
            // drops the service connection and loses the audio spoken meanwhile.
            if (_speechRecognizer == null || _recreateRecognizer)
            {
                global::Android.Util.Log.Debug("Hifz", "RAW create recognizer");
                _speechRecognizer?.Destroy();
                _speechRecognizer = SpeechRecognizer.CreateSpeechRecognizer(_context);
                _speechRecognizer!.SetRecognitionListener(this);
                _recreateRecognizer = false;
            }

            var intent = new Intent(RecognizerIntent.ActionRecognizeSpeech);
            intent.PutExtra(RecognizerIntent.ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm);
            intent.PutExtra(RecognizerIntent.ExtraLanguage, _languageCode);
            intent.PutExtra(RecognizerIntent.ExtraLanguagePreference, _languageCode);
            intent.PutExtra(RecognizerIntent.ExtraPartialResults, true);
            // Android 13+: otherwise Quran words such as الزبر come back censored
            intent.PutExtra("android.speech.extra.MASK_OFFENSIVE_WORDS", false);
            intent.PutExtra(RecognizerIntent.ExtraMaxResults, 3);
            // Longer silence timeouts for Quran recitation (must be int, not long)
            intent.PutExtra(RecognizerIntent.ExtraSpeechInputCompleteSilenceLengthMillis, 3000);
            intent.PutExtra(RecognizerIntent.ExtraSpeechInputPossiblyCompleteSilenceLengthMillis, 2000);
            intent.PutExtra(RecognizerIntent.ExtraSpeechInputMinimumLengthMillis, 1000);

            if (_useSegmentedSession)
                intent.PutExtra("android.speech.extra.SEGMENTED_SESSION", RecognizerIntent.ExtraSpeechInputCompleteSilenceLengthMillis);
            global::Android.Util.Log.Debug("Hifz", $"RAW start segmented={_useSegmentedSession}");

            _heardInSession = false;
            _segmentEnded = false;
            _lastPartialText = "";
            _shouldRestart = true;
            _consecutiveErrors = 0;
            _speechRecognizer.StartListening(intent);
            _isListening = true;
            ListeningStarted?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _isListening = false;
            MuteBeepSound(false);
            ErrorOccurred?.Invoke(this, $"Failed to start speech recognition: {ex.Message}");
        }
    }

    public void StopListening()
    {
        _shouldRestart = false;
        var wasListening = _isListening;
        _isListening = false;

        if (wasListening && _speechRecognizer != null)
        {
            try
            {
                _speechRecognizer.StopListening();
                _speechRecognizer.Cancel();
            }
            catch { }
        }

        MuteBeepSound(false);
        ListeningStopped?.Invoke(this, EventArgs.Empty);
    }

    private void MuteBeepSound(bool mute)
    {
        try
        {
            var audioManager = (AudioManager?)_context.GetSystemService(Context.AudioService);
            if (audioManager == null) return;

            if (mute)
            {
                // Mute all streams to suppress speech recognizer beeps
                audioManager.AdjustStreamVolume(global::Android.Media.Stream.Music, Adjust.Mute, 0);
                audioManager.AdjustStreamVolume(global::Android.Media.Stream.Notification, Adjust.Mute, 0);
                audioManager.AdjustStreamVolume(global::Android.Media.Stream.System, Adjust.Mute, 0);
                audioManager.AdjustStreamVolume(global::Android.Media.Stream.Ring, Adjust.Mute, 0);
            }
            else
            {
                // Restore audio
                audioManager.AdjustStreamVolume(global::Android.Media.Stream.Music, Adjust.Unmute, 0);
                audioManager.AdjustStreamVolume(global::Android.Media.Stream.Notification, Adjust.Unmute, 0);
                audioManager.AdjustStreamVolume(global::Android.Media.Stream.System, Adjust.Unmute, 0);
                audioManager.AdjustStreamVolume(global::Android.Media.Stream.Ring, Adjust.Unmute, 0);
            }
        }
        catch { }
    }

    private void RestartListening()
    {
        if (!_shouldRestart) return;

        try
        {
            _isListening = false;
            // Small delay before restarting to avoid rapid cycling
            var handler = new Handler(Looper.MainLooper!);
            handler.PostDelayed(() =>
            {
                if (_shouldRestart)
                {
                    StartListening();
                }
            }, RESTART_DELAY_MS);
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke(this, $"Failed to restart: {ex.Message}");
        }
    }

    // IRecognitionListener implementation
    public void OnReadyForSpeech(Bundle? @params) => global::Android.Util.Log.Debug("Hifz", "RAW ready");
    public void OnBeginningOfSpeech() => global::Android.Util.Log.Debug("Hifz", "RAW speech-begin");
    public void OnRmsChanged(float rmsdB) { }
    public void OnBufferReceived(byte[]? buffer) { }
    public void OnEndOfSpeech() => global::Android.Util.Log.Debug("Hifz", "RAW speech-end");

    public void OnResults(Bundle? results)
    {
        if (results == null) return;

        _consecutiveErrors = 0; // success resets the counter
        var matches = results.GetStringArrayList(SpeechRecognizer.ResultsRecognition);
        global::Android.Util.Log.Debug("Hifz", $"RAW results count={matches?.Count ?? -1} first='{(matches?.Count > 0 ? matches[0] : "")}'");
        if (matches != null && matches.Count > 0)
        {
            var bestResult = matches[0];
            if (!string.IsNullOrWhiteSpace(bestResult))
            {
                FinalResultReceived?.Invoke(this, bestResult);
            }
        }

        // Auto-restart for continuous listening
        RestartListening();
    }

    public void OnSegmentResults(Bundle segmentResults)
    {
        var text = segmentResults.GetStringArrayList(SpeechRecognizer.ResultsRecognition)?.FirstOrDefault();
        global::Android.Util.Log.Debug("Hifz", $"RAW segment '{text}'");
        if (!string.IsNullOrWhiteSpace(text))
            PartialResultReceived?.Invoke(this, text);
        _segmentEnded = true;
    }

    public void OnEndOfSegmentedSession()
    {
        global::Android.Util.Log.Debug("Hifz", "RAW segmented-session-end");
        RestartListening();
    }

    public void OnPartialResults(Bundle? partialResults)
    {
        if (partialResults == null) return;

        _consecutiveErrors = 0; // partial result means engine is working
        var matches = partialResults.GetStringArrayList(SpeechRecognizer.ResultsRecognition);
        if (matches != null && matches.Count > 0)
        {
            var bestResult = matches[0];
            if (!string.IsNullOrWhiteSpace(bestResult))
            {
                _heardInSession = true;
                // A new segment starts a fresh text unless the recognizer keeps accumulating
                if (_segmentEnded && !bestResult.StartsWith(_lastPartialText, StringComparison.Ordinal))
                {
                    global::Android.Util.Log.Debug("Hifz", "RAW new segment text");
                    ListeningStarted?.Invoke(this, EventArgs.Empty);
                }
                _segmentEnded = false;
                _lastPartialText = bestResult;
                PartialResultReceived?.Invoke(this, bestResult);
            }
        }
    }

    public void OnError(SpeechRecognizerError error)
    {
        global::Android.Util.Log.Debug("Hifz", $"RAW error {error}");
        if (!_shouldRestart) return; // late error from a session we already stopped
        _isListening = false;
        _consecutiveErrors++;
        if (_useSegmentedSession && !_heardInSession &&
            error is not (SpeechRecognizerError.NoMatch or SpeechRecognizerError.SpeechTimeout))
        {
            global::Android.Util.Log.Debug("Hifz", "RAW segmented session rejected, using normal mode");
            _useSegmentedSession = false;
            _recreateRecognizer = true;
            RestartListening();
            return;
        }
        _recreateRecognizer = error is not (SpeechRecognizerError.NoMatch or SpeechRecognizerError.SpeechTimeout);

        // If we keep failing, stop entirely
        if (_consecutiveErrors >= MAX_CONSECUTIVE_ERRORS)
        {
            _shouldRestart = false;
            SpeechEngineNotAvailable?.Invoke(this, EventArgs.Empty);
            return;
        }

        switch (error)
        {
            case SpeechRecognizerError.NoMatch:
            case SpeechRecognizerError.SpeechTimeout:
                // Normal — no speech detected, just restart
                RestartListening();
                break;
            case SpeechRecognizerError.Network:
            case SpeechRecognizerError.NetworkTimeout:
                // Try again — might work offline
                RestartListening();
                break;
            case SpeechRecognizerError.RecognizerBusy:
                // Wait a bit longer before retrying
                if (_shouldRestart)
                {
                    var handler = new Handler(Looper.MainLooper!);
                    handler.PostDelayed(() =>
                    {
                        if (_shouldRestart) StartListening();
                    }, 1000);
                }
                break;
            case SpeechRecognizerError.Client:
            case SpeechRecognizerError.InsufficientPermissions:
                // Fatal — speech engine not available or not permitted
                _shouldRestart = false;
                SpeechEngineNotAvailable?.Invoke(this, EventArgs.Empty);
                break;
            case SpeechRecognizerError.Server:
            default:
                // Transient errors (including ServerDisconnected) — just restart
                ErrorOccurred?.Invoke(this, $"Speech recognition error: {error}");
                RestartListening();
                break;
        }
    }

    public void OnEvent(int eventType, Bundle? @params) { }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopListening();
            _speechRecognizer?.Destroy();
            _speechRecognizer = null;
        }
        base.Dispose(disposing);
    }
}
