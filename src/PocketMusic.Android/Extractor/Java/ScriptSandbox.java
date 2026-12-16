package com.pocketmusic.extractor;

import android.content.Context;
import androidx.javascriptengine.IsolateStartupParameters;
import androidx.javascriptengine.JavaScriptIsolate;
import androidx.javascriptengine.JavaScriptSandbox;
import com.google.common.util.concurrent.ListenableFuture;
import java.util.concurrent.CancellationException;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.TimeoutException;

/**
 * The JavaScript sandbox of the system WebView with one V8 isolate that is kept for the next scripts. The app calls the methods off the main
 * thread, one evaluation at a time; {@link Evaluation#abort()} and {@link #close()} may come from another thread at any moment.
 * <p>
 * Every call into the WebView is a Binder call that can stall. None is made while the lock of this class is held, and aborting or closing
 * only detaches the isolate or the sandbox and leaves the closing to a thread of its own: neither waits for the WebView.
 */
public final class ScriptSandbox implements AutoCloseable {
    // The library binds one sandbox at a time: the next one waits until the last one has closed.
    private static final Object closings = new Object();
    private static CountDownLatch lastClosing = new CountDownLatch(0);

    private final JavaScriptSandbox sandbox;
    private final IsolateStartupParameters parameters;
    // Guarded by this.
    private JavaScriptIsolate isolate;
    private boolean closed;

    private ScriptSandbox(JavaScriptSandbox sandbox, long heapBytes, int resultBytes) {
        this.sandbox = sandbox;
        parameters = new IsolateStartupParameters();
        if (sandbox.isFeatureSupported(JavaScriptSandbox.JS_FEATURE_ISOLATE_MAX_HEAP_SIZE))
            parameters.setMaxHeapSizeBytes(heapBytes);
        parameters.setMaxEvaluationReturnSizeBytes(resultBytes);
    }

    /** Whether the last sandbox is still closing: until it has, no new one can be bound. */
    public static boolean isClosing() {
        synchronized (closings) {
            return lastClosing.getCount() > 0;
        }
    }

    /**
     * Binds the sandbox service of the WebView. Throws {@link StillClosing} at once while the last sandbox is still closing, and
     * {@link UnsupportedOperationException} when the WebView has no sandbox, or one that cannot take scripts and results larger than a binder
     * transaction or cannot end a running script. A connection that comes after the timeout is closed at once.
     */
    public static ScriptSandbox connect(Context context, long timeoutMillis, long heapBytes, int resultBytes) throws Exception {
        if (isClosing())
            throw new StillClosing();
        if (!JavaScriptSandbox.isSupported())
            throw new UnsupportedOperationException("The WebView of the device has no JavaScript sandbox.");
        ListenableFuture<JavaScriptSandbox> pending = JavaScriptSandbox.createConnectedInstanceAsync(context.getApplicationContext());
        JavaScriptSandbox sandbox;
        try {
            sandbox = pending.get(timeoutMillis, TimeUnit.MILLISECONDS);
        } catch (TimeoutException | InterruptedException exception) {
            pending.addListener(() -> closeLate(pending), Runnable::run);
            throw exception;
        } catch (ExecutionException exception) {
            throw cause(exception);
        }
        if (!sandbox.isFeatureSupported(JavaScriptSandbox.JS_FEATURE_EVALUATE_WITHOUT_TRANSACTION_LIMIT)
                || !sandbox.isFeatureSupported(JavaScriptSandbox.JS_FEATURE_ISOLATE_TERMINATION)) {
            closeInBackground(sandbox, null);
            throw new UnsupportedOperationException("The JavaScript sandbox of the WebView cannot take large scripts or end a running one.");
        }
        return new ScriptSandbox(sandbox, heapBytes, resultBytes);
    }

    /** The last sandbox has not closed yet, so the library cannot bind a new one: the challenges go to QuickJS meanwhile. */
    public static final class StillClosing extends Exception {
        private static final long serialVersionUID = 1L;

        StillClosing() {
            super("The last JavaScript sandbox is still closing.");
        }
    }

    /** An evaluation that can be aborted before it starts and while it runs. */
    public Evaluation prepare() {
        return new Evaluation();
    }

    /** Ends the sandbox process of the WebView in the background; the next sandbox waits for it. */
    @Override
    public void close() {
        JavaScriptIsolate current;
        synchronized (this) {
            if (closed)
                return;
            closed = true;
            current = isolate;
            isolate = null;
        }
        closeInBackground(sandbox, current);
    }

    // Takes the isolate away from the next scripts at once and closes it in the background, which ends a script that runs in it.
    private void retire(JavaScriptIsolate current) {
        synchronized (this) {
            if (isolate == current)
                isolate = null;
        }
        Thread closing = new Thread(() -> {
            try {
                current.close();
            } catch (RuntimeException ignored) {
                // The sandbox has died or closed meanwhile: the isolate went with it.
            }
        }, "ScriptSandbox isolate");
        closing.setDaemon(true);
        closing.start();
    }

    private static void closeInBackground(JavaScriptSandbox sandbox, JavaScriptIsolate current) {
        CountDownLatch done = new CountDownLatch(1);
        synchronized (closings) {
            lastClosing = done;
        }
        Thread closing = new Thread(() -> {
            try {
                // Closing the sandbox unbinds it first, which also frees calls that stall in its isolates.
                sandbox.close();
                if (current != null)
                    current.close();
            } catch (RuntimeException ignored) {
                // The sandbox has died meanwhile.
            } finally {
                done.countDown();
            }
        }, "ScriptSandbox close");
        closing.setDaemon(true);
        closing.start();
    }

    private static void closeLate(ListenableFuture<JavaScriptSandbox> pending) {
        try {
            closeInBackground(pending.get(), null);
        } catch (Exception ignored) {
            // The connection failed after all: there is nothing to close.
        }
    }

    private static Exception cause(ExecutionException exception) {
        Throwable cause = exception.getCause();
        return cause instanceof Exception ? (Exception) cause : exception;
    }

    /**
     * One script in the isolate. An abort that comes before the script is handed to the isolate keeps it from starting; one that comes later
     * retires the isolate the script runs in, which ends the script and keeps the isolate from the next one.
     */
    public final class Evaluation {
        // Guarded by the sandbox.
        private boolean aborted;
        private JavaScriptIsolate running;

        private Evaluation() {
        }

        /**
         * Evaluates the script and returns the string it ends with. The isolate is created at the first script and again after a script that
         * failed or was aborted.
         */
        public String run(String code, long timeoutMillis) throws Exception {
            long deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(timeoutMillis);
            JavaScriptIsolate current;
            synchronized (ScriptSandbox.this) {
                if (aborted)
                    throw new CancellationException("The script was aborted before it started.");
                if (closed)
                    throw new IllegalStateException("The sandbox is closed.");
                current = isolate;
            }
            if (current == null) {
                // A Binder call: outside the lock, so that an abort or a close does not wait for it.
                JavaScriptIsolate created = sandbox.createIsolate(parameters);
                boolean keep;
                synchronized (ScriptSandbox.this) {
                    keep = !closed && isolate == null;
                    if (keep)
                        isolate = created;
                }
                if (!keep) {
                    retire(created);
                    throw new IllegalStateException("The sandbox closed while the isolate was created.");
                }
                current = created;
            }
            synchronized (ScriptSandbox.this) {
                if (aborted)
                    throw new CancellationException("The script was aborted before it started.");
                // From now on an abort retires this isolate: the script either does not start in it or is ended there.
                running = current;
            }
            ListenableFuture<String> result;
            try {
                result = current.evaluateJavaScriptAsync(code);
            } catch (RuntimeException exception) {
                release(true);
                throw exception;
            }
            try {
                String output = result.get(Math.max(1, deadline - System.nanoTime()), TimeUnit.NANOSECONDS);
                // An abort that comes now leaves the isolate to the next script.
                release(false);
                return output;
            } catch (ExecutionException exception) {
                release(true);
                throw cause(exception);
            } catch (Exception exception) {
                release(true);
                throw exception;
            }
        }

        /** Ends the script: before it starts, it does not start; while it runs, its isolate is retired. Returns at once. */
        public void abort() {
            synchronized (ScriptSandbox.this) {
                aborted = true;
            }
            release(true);
        }

        // Lets go of the isolate of the script once, retiring it when the script failed or was aborted.
        private void release(boolean retire) {
            JavaScriptIsolate current;
            synchronized (ScriptSandbox.this) {
                current = running;
                running = null;
            }
            if (retire && current != null)
                retire(current);
        }
    }
}
