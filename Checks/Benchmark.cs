using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using OscRouter;

static partial class Checks
{
    static int BenchmarkLoopback(bool withWindow)
    {
        using var main = Local();
        using var copy = Local();
        using var first = Local();
        using var second = Local();
        first.SendTimeout = second.SendTimeout = 1000;
        using var port1 = Local();
        using var port2 = Local();
        var a = (IPEndPoint)port1.LocalEndPoint!;
        var b = (IPEndPoint)port2.LocalEndPoint!;
        var settings = new Settings([new(a.Port), new(b.Port)], Destination(main),
            [new(0, Match.通配, "/avatar/*/Eye*", Destination(copy))], new());
        using var router = new Router(settings);
        port1.Dispose();
        port2.Dispose();

        DirectoryInfo? directory = null;
        MainWindow? window = null;
        try
        {
            if (withWindow)
            {
                InitializeWpf();
                directory = NewTestDirectory();
                window = new MainWindow(router, Path.Combine(directory.FullName, "router.json"));
                window.Show();
                Pump();
            }
            else router.Apply(settings, saveTo: null);
            if (router.Active != 2) return BenchmarkFailed("Both benchmark listeners must start");
            return MeasureLoopback(main, copy, first, second, a, b, withWindow);
        }
        finally
        {
            window?.Close();
            directory?.Delete(recursive: true);
        }
    }

    static int BenchmarkFailed(string reason)
    {
        Console.Error.WriteLine($"Benchmark failed: {reason}");
        return 1;
    }

    static int MeasureLoopback(Socket main, Socket copy, Socket first, Socket second, IPEndPoint a, IPEndPoint b, bool withWindow)
    {
        const int rate = 10_000, maxRate = 20_000, total = rate * 2, maxBacklog = 250;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var stop = deadline.Token;
        var sent = new long[total];
        var mainTimes = new long[total];
        var copyTimes = new long[total];
        var packet = Packet(Eye, 0);
        int sentCount = 0, mainReceived = 0, copyReceived = 0;
        bool backlogStopped = false;

        void Receive(Socket socket, long[] times, ref int received)
        {
            var data = new byte[packet.Length];
            for (int i = 0; i < total && !stop.IsCancellationRequested; i++)
            {
                int size;
                try { size = socket.Receive(data); }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut) { break; }
                long timestamp = Stopwatch.GetTimestamp();
                Check(size == packet.Length, "Unexpected loopback payload length");
                int id = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(size - 4));
                Check((uint)id < total && times[id] == 0, "Invalid sequence ID or duplicate delivery");
                times[id] = timestamp;
                Volatile.Write(ref received, i + 1);
            }
        }

        var primary = Task.Factory.StartNew(() => Receive(main, mainTimes, ref mainReceived), TaskCreationOptions.LongRunning);
        var mirror = Task.Factory.StartNew(() => Receive(copy, copyTimes, ref copyReceived), TaskCreationOptions.LongRunning);
        var send = Task.Factory.StartNew(() =>
        {
            long interval = (Stopwatch.Frequency + rate - 1) / rate;
            long minGap = (Stopwatch.Frequency + maxRate - 1) / maxRate;
            long next = Stopwatch.GetTimestamp();
            for (int i = 0; i < total; i++)
            {
                while (Stopwatch.GetTimestamp() < next) Thread.SpinWait(8);
                if (stop.IsCancellationRequested) break;
                if (i - Math.Min(Volatile.Read(ref mainReceived), Volatile.Read(ref copyReceived)) >= maxBacklog)
                {
                    Volatile.Write(ref backlogStopped, true);
                    break; // Keep both receivers alive to drain until their normal receive timeout.
                }
                BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(packet.Length - 4), i);
                sent[i] = Stopwatch.GetTimestamp();
                if (i % 2 == 0) first.SendTo(packet, a); else second.SendTo(packet, b);
                Volatile.Write(ref sentCount, i + 1);
                // No catch-up after a scheduling delay; cap the combined rate even after a blocked send.
                next = Math.Max(sent[i] + interval, Stopwatch.GetTimestamp() + minGap);
            }
        }, TaskCreationOptions.LongRunning);
        var finished = Task.WhenAll(send, primary, mirror);
        bool timedOut;
        try
        {
            if (withWindow)
            {
                while (!finished.IsCompleted && !stop.IsCancellationRequested)
                {
                    Pump();
                    Thread.Sleep(1);
                }
            }
            else Task.WhenAny(finished, Task.Delay(Timeout.Infinite, stop)).GetAwaiter().GetResult();
            timedOut = !finished.IsCompleted || stop.IsCancellationRequested;
        }
        finally
        {
            deadline.Cancel();
            if (!finished.IsCompleted)
            {
                main.Dispose();
                copy.Dispose();
                first.Dispose();
                second.Dispose();
                Task.WhenAny(finished, Task.Delay(1000)).GetAwaiter().GetResult();
            }
        }

        int actualSent = Volatile.Read(ref sentCount);
        double seconds = actualSent > 1 ? (sent[actualSent - 1] - sent[0]) / (double)Stopwatch.Frequency : 0;
        string measuredRate = seconds > 0 ? $"{(actualSent - 1) / seconds:F0} messages/s" : "rate unavailable";
        Console.WriteLine($"Loopback ({(withWindow ? "WPF" : "engine")}): {actualSent}/{total} sent / {seconds:F4} s = {measuredRate} (target {rate} messages/s)");
        bool Report(string label, long[] times)
        {
            // A worker still unwinding from deadline abort must not race the in-place sort.
            bool complete = finished.IsCompleted;
            var delays = complete ? times : new long[actualSent];
            int count = 0;
            for (int i = 0; i < actualSent; i++)
            {
                long timestamp = Volatile.Read(ref times[i]);
                if (timestamp != 0) delays[count++] = timestamp - sent[i];
            }
            Array.Sort(delays, 0, count);
            const double ms = 1000.0;
            double p50 = count == 0 ? double.NaN : delays[count / 2] * ms / Stopwatch.Frequency;
            double p99 = count == 0 ? double.NaN : delays[(int)Math.Ceiling(count * .99) - 1] * ms / Stopwatch.Frequency;
            Console.WriteLine($"{label}: received={count} lost={actualSent - count} P50={p50:F4} ms P99={p99:F4} ms");
            return actualSent != 0 && count == actualSent && p99 < 2;
        }
        bool delivered = Report("main", mainTimes) & Report("copy", copyTimes);
        if (timedOut) return BenchmarkFailed("Deadline exceeded");
        finished.GetAwaiter().GetResult();
        if (Volatile.Read(ref backlogStopped)) return BenchmarkFailed($"Stopped when a sink backlog reached {maxBacklog} packets");
        if (actualSent != total || !delivered)
            return BenchmarkFailed($"Expected {total} sends, zero loss and P99 < 2 ms on both sinks");
        return 0;
    }

    static void BenchmarkUi()
    {
        const int paths = 4096, updates = 200, rounds = 5;
        InitializeWpf();
        var directory = NewTestDirectory();
        try
        {
            byte[] arguments = [.. StringBytes(",i"), .. Number(0)];
            foreach (bool gpu in new[] { true, false })
            {
                var names = Enumerable.Range(0, paths).Select(i => $"/avatar/parameters/Bench{i:D4}").ToArray();
                using var sink = Local();
                using var reservation = Local();
                int port = Port(reservation);
                using var router = new Router(new Settings([new(port)], Destination(sink), [], new()) { UseGpuRendering = gpu });
                reservation.Dispose();
                var window = new MainWindow(router, Path.Combine(directory.FullName, "router.json"));
                try
                {
                    window.Show();
                    Pump();
                    Check(router.Active == 1 && window.Paths.IsVisible && window.Paths.Items.Count == 0 &&
                        PresentationSource.FromVisual(window)?.CompositionTarget is HwndTarget target &&
                        target.RenderMode == (gpu ? RenderMode.Default : RenderMode.SoftwareOnly), "UI benchmark window not ready");
                    BinaryPrimitives.WriteInt32BigEndian(arguments.AsSpan(4), 0);
                    foreach (string path in names) router.Traffic.Record(port, 1, path, arguments);
                    double MeasureRefresh()
                    {
                        long start = Stopwatch.GetTimestamp();
                        window.RefreshMonitor();
                        window.UpdateLayout();
                        Pump();
                        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    }
                    void CheckVisibleRow(int index, string name, int value, int expectedCount)
                    {
                        object row = window.Paths.Items[index];
                        Check(window.Paths.Items.Count == paths && row is MainWindow.PathRow path && path.Path == name && path.Count == expectedCount &&
                            window.Paths.Columns[0].GetCellContent(row) is TextBlock { IsVisible: true } address && address.Text == name &&
                            window.Paths.Columns[1].GetCellContent(row) is TextBlock { IsVisible: true } preview &&
                            preview.Text == value.ToString() &&
                            window.Paths.Columns[2].GetCellContent(row) is TextBlock { IsVisible: true } count &&
                            count.Text == expectedCount.ToString(), "UI benchmark did not render the expected path, value and count");
                    }
                    double initial = MeasureRefresh();
                    CheckVisibleRow(0, names[0], 0, 1);
                    Console.WriteLine($"WPF ({(gpu ? "GPU enabled" : "software")}): {paths} initial={initial:F2} ms (refresh, binding and layout/render dispatch)");
                    void MeasureBatch(int size, bool evict, int previousUpdates)
                    {
                        double sum = 0, max = 0;
                        for (int round = 1; round <= rounds; round++)
                        {
                            // The first 200 paths are hot. Scroll to each untouched LRU batch before timing.
                            int index = evict ? updates + (round - 1) * size : 0;
                            if (evict)
                            {
                                window.Paths.ScrollIntoView(window.Paths.Items[index + size - 1]);
                                Pump();
                                window.Paths.ScrollIntoView(window.Paths.Items[index]);
                                Pump();
                            }
                            int value = previousUpdates + round;
                            BinaryPrimitives.WriteInt32BigEndian(arguments.AsSpan(4), value);
                            for (int i = index; i < index + size; i++)
                            {
                                if (evict) names[i] = $"/avatar/parameters/New{i:D4}";
                                router.Traffic.Record(port, 1, names[i], arguments);
                            }
                            double elapsed = MeasureRefresh();
                            CheckVisibleRow(index, names[index], value, evict ? 1 : value + 1);
                            sum += elapsed;
                            max = Math.Max(max, elapsed);
                        }
                        Console.WriteLine($"  {size} {(evict ? "evictions" : "updates")} x {rounds}: mean={sum / rounds:F2} ms max={max:F2} ms");
                    }
                    MeasureBatch(updates, false, 0);
                    MeasureBatch(50, false, rounds);
                    MeasureBatch(50, true, 0);
                }
                finally { window.Close(); }
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
