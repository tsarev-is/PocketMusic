using System.ComponentModel;
using System.Diagnostics;

namespace PocketMusic.Tests.Extractor;

/// <summary>
/// The Java side of the V8 sandbox of the WebView, compiled with the JDK of the desktop against small stand-ins of AndroidX JavaScriptEngine:
/// an abort that comes before the script is handed to the isolate keeps it from starting, one that comes while it runs ends it, a sandbox
/// that cannot end a running script or connects too late is not used, and no abort or close waits for a call into the WebView that stalls.
/// </summary>
public sealed class ScriptSandboxTests
{
    private static readonly string[] Checks =
    [
        "a script runs",
        "the next script uses the same isolate",
        "an abort before the start keeps the script from starting",
        "an abort while the script runs ends it",
        "the script after an abort gets a new isolate",
        "an abort after the end leaves the isolate to the next script",
        "a script that runs too long is ended",
        "a sandbox that cannot end a running script is not used",
        "a sandbox that connects after the timeout is closed",
        "an abort and a close return at once while the isolate is being created",
        "a script whose isolate was created after an abort does not start",
        "a sandbox closed during the creation of its isolate is closed in the background",
        "a script hangs in the isolate",
        "an abort returns at once while the isolate does not close",
        "the next script gets a new isolate while the old one is still closing",
        "a new sandbox is refused at once while the last one closes",
        "a new sandbox comes once the last one has closed",
    ];

    [Test]
    public async Task AbortsComeBeforeOrDuringAScriptAndBothEndIt()
    {
        var root = Directory.CreateTempSubdirectory("pm-sandbox-").FullName;
        try
        {
            var sources = new List<string> { RepositoryPaths.File("src", "PocketMusic.Android", "Extractor", "Java", "ScriptSandbox.java") };
            foreach (var (path, text) in StandIns)
            {
                var file = Path.Combine(root, "src", path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllTextAsync(file, text);
                sources.Add(file);
            }

            var classes = Path.Combine(root, "classes");
            var (compiled, compileOutput) = await RunAsync("javac", ["-d", classes, "-Xlint:none", .. sources]);
            Assert.That(compiled, Is.Zero, compileOutput);
            var (exit, output) = await RunAsync("java", ["-cp", classes, "Main"]);

            Assert.That(exit, Is.Zero, output);
            Assert.That(output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()), Is.EqualTo(Checks.Select(c => "ok " + c)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<(int Exit, string Output)> RunAsync(string tool, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        Process process;
        try
        {
            process = Process.Start(info) ?? throw new IOException("No " + tool + ".");
        }
        catch (Win32Exception)
        {
            Assert.Ignore("The JDK is not installed.");
            throw;
        }

        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120));
            return (process.ExitCode, await output + await errors);
        }
    }

    // The parts of Android, Guava and AndroidX JavaScriptEngine that the class uses, and the scenarios.
    private static readonly (string Path, string Text)[] StandIns =
    [
        ("android/content/Context.java", """
            package android.content;

            public class Context {
                public Context getApplicationContext() {
                    return this;
                }
            }
            """),
        ("com/google/common/util/concurrent/ListenableFuture.java", """
            package com.google.common.util.concurrent;

            import java.util.concurrent.Executor;
            import java.util.concurrent.Future;

            public interface ListenableFuture<V> extends Future<V> {
                void addListener(Runnable listener, Executor executor);
            }
            """),
        ("androidx/javascriptengine/Pending.java", """
            package androidx.javascriptengine;

            import com.google.common.util.concurrent.ListenableFuture;
            import java.util.concurrent.CompletableFuture;
            import java.util.concurrent.Executor;

            public final class Pending<V> extends CompletableFuture<V> implements ListenableFuture<V> {
                @Override
                public void addListener(Runnable listener, Executor executor) {
                    whenComplete((value, error) -> executor.execute(listener));
                }
            }
            """),
        ("androidx/javascriptengine/IsolateStartupParameters.java", """
            package androidx.javascriptengine;

            public final class IsolateStartupParameters {
                public void setMaxHeapSizeBytes(long size) {
                }

                public void setMaxEvaluationReturnSizeBytes(int size) {
                }
            }
            """),
        ("androidx/javascriptengine/JavaScriptIsolate.java", """
            package androidx.javascriptengine;

            import com.google.common.util.concurrent.ListenableFuture;
            import java.util.ArrayList;
            import java.util.List;
            import java.util.concurrent.atomic.AtomicInteger;

            // A script named "hang" runs until its isolate is closed; any other one ends at once.
            public final class JavaScriptIsolate implements AutoCloseable {
                public static final AtomicInteger submitted = new AtomicInteger();
                // Set, a close waits for it, as a Binder call that stalls.
                public static volatile java.util.concurrent.CountDownLatch stallClose;
                private final List<Pending<String>> pending = new ArrayList<>();
                private boolean closed;

                public synchronized ListenableFuture<String> evaluateJavaScriptAsync(String code) {
                    submitted.incrementAndGet();
                    Pending<String> result = new Pending<>();
                    if (closed)
                        result.completeExceptionally(new IllegalStateException("isolate closed"));
                    else if (code.equals("hang"))
                        pending.add(result);
                    else
                        result.complete("ran " + code);
                    return result;
                }

                @Override
                public void close() {
                    java.util.concurrent.CountDownLatch stall = stallClose;
                    if (stall != null) {
                        try {
                            stall.await();
                        } catch (InterruptedException ignored) {
                        }
                    }
                    List<Pending<String>> left;
                    synchronized (this) {
                        closed = true;
                        left = new ArrayList<>(pending);
                        pending.clear();
                    }
                    for (Pending<String> result : left)
                        result.completeExceptionally(new IllegalStateException("isolate closed"));
                }
            }
            """),
        ("androidx/javascriptengine/JavaScriptSandbox.java", """
            package androidx.javascriptengine;

            import android.content.Context;
            import com.google.common.util.concurrent.ListenableFuture;
            import java.util.Arrays;
            import java.util.HashSet;
            import java.util.Set;
            import java.util.concurrent.atomic.AtomicInteger;

            public final class JavaScriptSandbox implements AutoCloseable {
                public static final String JS_FEATURE_ISOLATE_TERMINATION = "JS_FEATURE_ISOLATE_TERMINATION";
                public static final String JS_FEATURE_ISOLATE_MAX_HEAP_SIZE = "JS_FEATURE_ISOLATE_MAX_HEAP_SIZE";
                public static final String JS_FEATURE_EVALUATE_WITHOUT_TRANSACTION_LIMIT = "JS_FEATURE_EVALUATE_WITHOUT_TRANSACTION_LIMIT";
                public static final Set<String> features = new HashSet<>(Arrays.asList(
                    JS_FEATURE_ISOLATE_TERMINATION, JS_FEATURE_ISOLATE_MAX_HEAP_SIZE, JS_FEATURE_EVALUATE_WITHOUT_TRANSACTION_LIMIT));
                public static final AtomicInteger isolates = new AtomicInteger();
                public static Pending<JavaScriptSandbox> next;
                public static volatile JavaScriptSandbox last;
                // Set, the creation of an isolate waits for it, as a Binder call that stalls; creating tells that it has begun.
                public static volatile java.util.concurrent.CountDownLatch stallCreate;
                public static final java.util.concurrent.Semaphore creating = new java.util.concurrent.Semaphore(0);
                public volatile boolean closed;

                public static boolean isSupported() {
                    return true;
                }

                public static ListenableFuture<JavaScriptSandbox> createConnectedInstanceAsync(Context context) {
                    if (next != null)
                        return next;
                    Pending<JavaScriptSandbox> connected = new Pending<>();
                    last = new JavaScriptSandbox();
                    connected.complete(last);
                    return connected;
                }

                public boolean isFeatureSupported(String feature) {
                    return features.contains(feature);
                }

                public JavaScriptIsolate createIsolate(IsolateStartupParameters parameters) {
                    creating.release();
                    java.util.concurrent.CountDownLatch stall = stallCreate;
                    if (stall != null) {
                        try {
                            stall.await();
                        } catch (InterruptedException ignored) {
                        }
                    }
                    isolates.incrementAndGet();
                    return new JavaScriptIsolate();
                }

                @Override
                public void close() {
                    closed = true;
                }
            }
            """),
        ("Main.java", """
            import android.content.Context;
            import androidx.javascriptengine.JavaScriptIsolate;
            import androidx.javascriptengine.JavaScriptSandbox;
            import androidx.javascriptengine.Pending;
            import com.pocketmusic.extractor.ScriptSandbox;
            import java.util.concurrent.CancellationException;
            import java.util.concurrent.CountDownLatch;
            import java.util.concurrent.TimeoutException;

            public final class Main {
                private static final long SECOND = 1_000_000_000L;

                private static void check(boolean condition, String what) {
                    if (!condition)
                        throw new AssertionError(what);
                    System.out.println("ok " + what);
                }

                private static boolean fails(ScriptSandbox.Evaluation evaluation, String code, long timeoutMillis, Class<?> expected) {
                    try {
                        evaluation.run(code, timeoutMillis);
                        return false;
                    } catch (Exception exception) {
                        return expected.isInstance(exception);
                    }
                }

                public static void main(String[] args) throws Exception {
                    ScriptSandbox sandbox = ScriptSandbox.connect(new Context(), 1000, 1, 1);
                    check(sandbox.prepare().run("a", 1000).equals("ran a"), "a script runs");
                    check(sandbox.prepare().run("b", 1000).equals("ran b") && JavaScriptSandbox.isolates.get() == 1,
                        "the next script uses the same isolate");

                    ScriptSandbox.Evaluation early = sandbox.prepare();
                    early.abort();
                    int submitted = JavaScriptIsolate.submitted.get();
                    long started = System.nanoTime();
                    check(fails(early, "hang", 60_000, CancellationException.class) && JavaScriptIsolate.submitted.get() == submitted
                        && System.nanoTime() - started < SECOND, "an abort before the start keeps the script from starting");

                    ScriptSandbox.Evaluation running = sandbox.prepare();
                    Thread abort = new Thread(() -> {
                        try {
                            Thread.sleep(200);
                        } catch (InterruptedException ignored) {
                        }
                        running.abort();
                    });
                    abort.start();
                    started = System.nanoTime();
                    check(fails(running, "hang", 60_000, IllegalStateException.class) && System.nanoTime() - started < 5 * SECOND,
                        "an abort while the script runs ends it");
                    abort.join();
                    check(sandbox.prepare().run("c", 1000).equals("ran c") && JavaScriptSandbox.isolates.get() == 2,
                        "the script after an abort gets a new isolate");

                    ScriptSandbox.Evaluation done = sandbox.prepare();
                    done.run("d", 1000);
                    done.abort();
                    check(sandbox.prepare().run("e", 1000).equals("ran e") && JavaScriptSandbox.isolates.get() == 2,
                        "an abort after the end leaves the isolate to the next script");

                    check(fails(sandbox.prepare(), "hang", 200, TimeoutException.class)
                        && sandbox.prepare().run("f", 1000).equals("ran f") && JavaScriptSandbox.isolates.get() == 3,
                        "a script that runs too long is ended");

                    JavaScriptSandbox.features.remove(JavaScriptSandbox.JS_FEATURE_ISOLATE_TERMINATION);
                    boolean refused;
                    try {
                        ScriptSandbox.connect(new Context(), 1000, 1, 1);
                        refused = false;
                    } catch (UnsupportedOperationException expected) {
                        refused = true;
                    }
                    check(refused, "a sandbox that cannot end a running script is not used");
                    JavaScriptSandbox.features.add(JavaScriptSandbox.JS_FEATURE_ISOLATE_TERMINATION);
                    eventually(() -> !ScriptSandbox.isClosing());

                    Pending<JavaScriptSandbox> late = new Pending<>();
                    JavaScriptSandbox.next = late;
                    boolean timedOut;
                    try {
                        ScriptSandbox.connect(new Context(), 100, 1, 1);
                        timedOut = false;
                    } catch (TimeoutException expected) {
                        timedOut = true;
                    }
                    JavaScriptSandbox lateSandbox = new JavaScriptSandbox();
                    late.complete(lateSandbox);
                    check(timedOut && eventually(() -> lateSandbox.closed), "a sandbox that connects after the timeout is closed");
                    JavaScriptSandbox.next = null;

                    // The creation of the isolate stalls in the WebView.
                    eventually(() -> !ScriptSandbox.isClosing());
                    ScriptSandbox stalled = ScriptSandbox.connect(new Context(), 1000, 1, 1);
                    JavaScriptSandbox stalledSandbox = JavaScriptSandbox.last;
                    CountDownLatch release = new CountDownLatch(1);
                    JavaScriptSandbox.stallCreate = release;
                    JavaScriptSandbox.creating.drainPermits();
                    ScriptSandbox.Evaluation waiting = stalled.prepare();
                    Exception[] thrown = new Exception[1];
                    Thread creator = new Thread(() -> {
                        try {
                            waiting.run("a", 60_000);
                        } catch (Exception exception) {
                            thrown[0] = exception;
                        }
                    });
                    creator.start();
                    JavaScriptSandbox.creating.acquire();
                    started = System.nanoTime();
                    waiting.abort();
                    stalled.close();
                    check(System.nanoTime() - started < SECOND, "an abort and a close return at once while the isolate is being created");
                    JavaScriptSandbox.stallCreate = null;
                    release.countDown();
                    creator.join(5_000);
                    check(!creator.isAlive() && (thrown[0] instanceof CancellationException || thrown[0] instanceof IllegalStateException),
                        "a script whose isolate was created after an abort does not start");
                    check(eventually(() -> stalledSandbox.closed), "a sandbox closed during the creation of its isolate is closed in the background");

                    // The isolate of an aborted script does not close.
                    eventually(() -> !ScriptSandbox.isClosing());
                    ScriptSandbox slow = ScriptSandbox.connect(new Context(), 1000, 1, 1);
                    slow.prepare().run("x", 1000);
                    CountDownLatch closing = new CountDownLatch(1);
                    JavaScriptIsolate.stallClose = closing;
                    ScriptSandbox.Evaluation hanging = slow.prepare();
                    int before = JavaScriptIsolate.submitted.get();
                    Thread hang = new Thread(() -> fails(hanging, "hang", 60_000, Exception.class));
                    hang.start();
                    check(eventually(() -> JavaScriptIsolate.submitted.get() > before), "a script hangs in the isolate");
                    started = System.nanoTime();
                    hanging.abort();
                    check(System.nanoTime() - started < SECOND, "an abort returns at once while the isolate does not close");
                    int created = JavaScriptSandbox.isolates.get();
                    check(slow.prepare().run("g", 1000).equals("ran g") && JavaScriptSandbox.isolates.get() == created + 1,
                        "the next script gets a new isolate while the old one is still closing");

                    // The library binds one sandbox at a time: while the last one closes, the challenges go to QuickJS at once.
                    slow.close();
                    started = System.nanoTime();
                    boolean refusedWhileClosing;
                    try {
                        ScriptSandbox.connect(new Context(), 60_000, 1, 1);
                        refusedWhileClosing = false;
                    } catch (ScriptSandbox.StillClosing expected) {
                        refusedWhileClosing = true;
                    }
                    check(refusedWhileClosing && ScriptSandbox.isClosing() && System.nanoTime() - started < SECOND,
                        "a new sandbox is refused at once while the last one closes");
                    JavaScriptIsolate.stallClose = null;
                    closing.countDown();
                    hang.join(5_000);
                    check(eventually(() -> !ScriptSandbox.isClosing())
                        && ScriptSandbox.connect(new Context(), 2000, 1, 1).prepare().run("h", 1000).equals("ran h"),
                        "a new sandbox comes once the last one has closed");
                }

                private static boolean eventually(java.util.function.BooleanSupplier condition) throws InterruptedException {
                    long until = System.nanoTime() + 5 * SECOND;
                    while (!condition.getAsBoolean() && System.nanoTime() < until)
                        Thread.sleep(10);
                    return condition.getAsBoolean();
                }
            }
            """),
    ];
}
