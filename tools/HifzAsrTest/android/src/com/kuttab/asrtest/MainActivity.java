package com.kuttab.asrtest;

import android.app.Activity;
import android.content.Intent;
import android.media.AudioFormat;
import android.os.*;
import android.speech.*;
import android.util.Log;
import android.view.WindowManager;
import android.widget.TextView;
import java.io.*;
import java.net.*;
import java.util.*;
import java.util.concurrent.*;
import org.json.*;

/** Pulls PCM jobs from the PC, feeds them to SpeechRecognizer and posts back every callback. */
public class MainActivity extends Activity {
    static final int BYTES_PER_SEC = 32000;
    final Handler main = new Handler(Looper.getMainLooper());
    volatile boolean stopped;
    TextView view;

    @Override protected void onCreate(Bundle b) {
        super.onCreate(b);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        view = new TextView(this);
        setContentView(view);
        String server = getIntent().getStringExtra("server");
        int workers = getIntent().getIntExtra("workers", 1);
        for (int i = 0; i < workers; i++) {
            int id = i;
            new Thread(() -> loop(server, id)).start();
        }
    }

    @Override protected void onDestroy() { stopped = true; super.onDestroy(); }

    void loop(String server, int worker) {
        int failures = 0;
        while (!stopped && failures < 30) {
            try {
                HttpURLConnection c = (HttpURLConnection) new URL(server + "/job?w=" + worker).openConnection();
                c.setConnectTimeout(5000);
                c.setReadTimeout(60000);
                int code = c.getResponseCode();
                if (code == 410) break;
                if (code != 200) { Thread.sleep(500); continue; }
                String id = c.getHeaderField("X-Id"), mode = c.getHeaderField("X-Mode");
                double speed = Double.parseDouble(c.getHeaderField("X-Speed"));
                byte[] pcm = readAll(c.getInputStream());
                main.post(() -> view.setText(id));
                byte[] out = new Session(pcm, speed, mode).run(id).toString().getBytes("UTF-8");
                HttpURLConnection p = (HttpURLConnection) new URL(server + "/result").openConnection();
                p.setDoOutput(true);
                p.setRequestMethod("POST");
                p.getOutputStream().write(out);
                p.getResponseCode();
                failures = 0;
            } catch (Exception e) {
                failures++;
                Log.w("AsrTest", "worker " + worker, e);
                SystemClock.sleep(1000);
            }
        }
        main.post(() -> view.setText("done"));
    }

    static byte[] readAll(InputStream in) throws IOException {
        ByteArrayOutputStream o = new ByteArrayOutputStream();
        byte[] buf = new byte[65536];
        for (int n; (n = in.read(buf)) > 0; ) o.write(buf, 0, n);
        return o.toByteArray();
    }

    class Session implements RecognitionListener {
        final byte[] pcm; final double speed; final String mode;
        final JSONArray events = new JSONArray();
        final CountDownLatch done = new CountDownLatch(1);
        SpeechRecognizer rec;
        long t0;
        volatile long lastEvent;
        volatile long fedAt = -1;

        Session(byte[] pcm, double speed, String mode) { this.pcm = pcm; this.speed = speed; this.mode = mode; }

        JSONObject run(String id) throws Exception {
            ParcelFileDescriptor[] pipe = ParcelFileDescriptor.createPipe();
            t0 = lastEvent = SystemClock.elapsedRealtime();
            main.post(() -> {
                try {
                    rec = SpeechRecognizer.createSpeechRecognizer(MainActivity.this);
                    rec.setRecognitionListener(this);
                    rec.startListening(intent(pipe[0]));
                } catch (Exception e) { add("exception", e.toString()); done.countDown(); }
            });
            Thread feeder = new Thread(() -> feed(pipe[1]));
            feeder.start();
            // no callback for a while after all audio was delivered means the session hangs
            while (!done.await(500, TimeUnit.MILLISECONDS)) {
                long now = SystemClock.elapsedRealtime();
                boolean fed = fedAt >= 0;
                if (now - Math.max(lastEvent, fedAt) > (fed ? 15000 : 45000)) { add("timeout", fed ? "after-audio" : "during-audio"); break; }
            }
            long wall = SystemClock.elapsedRealtime() - t0;
            CountDownLatch gone = new CountDownLatch(1);
            main.post(() -> { if (rec != null) rec.destroy(); gone.countDown(); });
            gone.await(5, TimeUnit.SECONDS);
            try { pipe[0].close(); } catch (IOException ignored) { }
            feeder.join(3000);
            synchronized (events) {
                return new JSONObject().put("id", id).put("wallMs", wall).put("fedMs", fedAt < 0 ? -1 : fedAt - t0)
                    .put("audioMs", pcm.length * 1000L / BYTES_PER_SEC).put("events", events);
            }
        }

        void feed(ParcelFileDescriptor fd) {
            try (OutputStream o = new ParcelFileDescriptor.AutoCloseOutputStream(fd)) {
                int chunk = 3200;
                long start = SystemClock.elapsedRealtime();
                for (int p = 0; p < pcm.length; p += chunk) {
                    o.write(pcm, p, Math.min(chunk, pcm.length - p));
                    if (speed > 0) {
                        long due = start + (long) ((p + chunk) * 1000.0 / BYTES_PER_SEC / speed);
                        long wait = due - SystemClock.elapsedRealtime();
                        if (wait > 0) SystemClock.sleep(wait);
                    }
                }
            } catch (IOException e) { add("feed-error", e.toString()); }
            fedAt = SystemClock.elapsedRealtime();
        }

        /** Must stay identical to SpeechRecognitionService.StartListening (asrtest.py checks that). */
        Intent intent(ParcelFileDescriptor audio) {
            Intent i = new Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH);
            i.putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM);
            i.putExtra(RecognizerIntent.EXTRA_LANGUAGE, "ar");
            i.putExtra(RecognizerIntent.EXTRA_LANGUAGE_PREFERENCE, "ar");
            i.putExtra(RecognizerIntent.EXTRA_PARTIAL_RESULTS, true);
            i.putExtra("android.speech.extra.MASK_OFFENSIVE_WORDS", false);
            i.putExtra(RecognizerIntent.EXTRA_MAX_RESULTS, 3);
            i.putExtra(RecognizerIntent.EXTRA_SPEECH_INPUT_COMPLETE_SILENCE_LENGTH_MILLIS, 3000);
            i.putExtra(RecognizerIntent.EXTRA_SPEECH_INPUT_POSSIBLY_COMPLETE_SILENCE_LENGTH_MILLIS, 2000);
            i.putExtra(RecognizerIntent.EXTRA_SPEECH_INPUT_MINIMUM_LENGTH_MILLIS, 1000);
            // Test-only: audio comes from the pipe. In "audio" mode the session ends with the audio.
            i.putExtra(RecognizerIntent.EXTRA_SEGMENTED_SESSION, mode.equals("audio")
                ? RecognizerIntent.EXTRA_AUDIO_SOURCE : RecognizerIntent.EXTRA_SPEECH_INPUT_COMPLETE_SILENCE_LENGTH_MILLIS);
            i.putExtra(RecognizerIntent.EXTRA_AUDIO_SOURCE, audio);
            i.putExtra(RecognizerIntent.EXTRA_AUDIO_SOURCE_CHANNEL_COUNT, 1);
            i.putExtra(RecognizerIntent.EXTRA_AUDIO_SOURCE_ENCODING, AudioFormat.ENCODING_PCM_16BIT);
            i.putExtra(RecognizerIntent.EXTRA_AUDIO_SOURCE_SAMPLING_RATE, 16000);
            return i;
        }

        void add(String type, String text) {
            lastEvent = SystemClock.elapsedRealtime();
            synchronized (events) { events.put(new JSONArray().put(lastEvent - t0).put(type).put(text == null ? "" : text)); }
        }
        String first(Bundle b) {
            ArrayList<String> l = b == null ? null : b.getStringArrayList(SpeechRecognizer.RESULTS_RECOGNITION);
            return l == null || l.isEmpty() ? "" : l.get(0);
        }
        public void onReadyForSpeech(Bundle p) { add("ready", ""); }
        public void onBeginningOfSpeech() { add("begin", ""); }
        public void onRmsChanged(float v) { }
        public void onBufferReceived(byte[] b) { }
        public void onEndOfSpeech() { add("end", ""); }
        public void onError(int e) { add("error", "" + e); done.countDown(); }
        public void onResults(Bundle b) { add("results", first(b)); done.countDown(); }
        public void onPartialResults(Bundle b) { add("partial", first(b)); }
        public void onSegmentResults(Bundle b) { add("segment", first(b)); }
        public void onEndOfSegmentedSession() { add("session-end", ""); done.countDown(); }
        public void onEvent(int t, Bundle p) { }
    }
}
