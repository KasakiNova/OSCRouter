using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using OscRouter;

static partial class Checks
{
    static async Task<int> BenchmarkLoopback(bool withWindow)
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
                directory = NewTestDirectory();
                window = new MainWindow(router, Path.Combine(directory.FullName, "router.json"));
                window.Activate();
                await Until(() => Visible(window.Paths) && window.Inputs.Items.Count == 2, "Benchmark window did not load");
            }
            else router.Apply(settings, saveTo: null);
            if (router.Active != 2) return BenchmarkFailed("Both benchmark listeners must start");
            return await MeasureLoopback(main, copy, first, second, a, b, withWindow);
        }
        finally
        {
            window?.ExitApplication();
            directory?.Delete(recursive: true);
        }
    }

    static int BenchmarkFailed(string reason)
    {
        Console.Error.WriteLine($"Benchmark failed: {reason}");
        return 1;
    }

    static async Task<int> MeasureLoopback(Socket main, Socket copy, Socket first, Socket second, IPEndPoint a, IPEndPoint b, bool withWindow)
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
            await Task.WhenAny(finished, Task.Delay(Timeout.Infinite, stop));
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
                await Task.WhenAny(finished, Task.Delay(1000));
            }
        }

        int actualSent = Volatile.Read(ref sentCount);
        double seconds = actualSent > 1 ? (sent[actualSent - 1] - sent[0]) / (double)Stopwatch.Frequency : 0;
        string measuredRate = seconds > 0 ? $"{(actualSent - 1) / seconds:F0} messages/s" : "rate unavailable";
        Console.WriteLine($"Loopback ({(withWindow ? "WinUI" : "engine")}): {actualSent}/{total} sent / {seconds:F4} s = {measuredRate} (target {rate} messages/s)");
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
        await finished;
        if (Volatile.Read(ref backlogStopped)) return BenchmarkFailed($"Stopped when a sink backlog reached {maxBacklog} packets");
        if (actualSent != total || !delivered)
            return BenchmarkFailed($"Expected {total} sends, zero loss and P99 < 2 ms on both sinks");
        return 0;
    }

    static async Task<int> BenchmarkUi()
    {
        const int paths = 4096, updates = 200, rounds = 5;
        byte[] arguments = [.. StringBytes(",i"), .. Number(0)];
        var names = Enumerable.Range(0, paths).Select(i => $"/avatar/parameters/Bench{i:D4}").ToArray();
        using var sink = Local();
        using var reservation = Local();
        int port = Port(reservation);
        using var router = new Router(new Settings([new(port)], Destination(sink), [], new()));
        reservation.Dispose();
        var directory = NewTestDirectory();
        var window = new MainWindow(router, Path.Combine(directory.FullName, "router.json"));
        var table = window.Paths;
        try
        {
            window.Activate();
            await Until(() => router.Active == 1 && Visible(table) && table.Items.Count == 0, "UI benchmark window not ready");
            foreach (string path in names) router.Traffic.Record(port, 1, path, arguments);
            async Task<double> MeasureRefresh()
            {
                long start = Stopwatch.GetTimestamp();
                window.RefreshMonitor();
                window.MainRoot.UpdateLayout();
                await Idle();
                return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            void CheckVisibleRow(int index, string name, int value, int expectedCount)
            {
                var cells = Cells(table, index);
                Check(table.Items.Count == paths && table.Items[index] is PathRow path && path.Path == name && path.Count == expectedCount &&
                    cells[0].Text == name && cells[1].Text == value.ToString() && cells[2].Text == expectedCount.ToString(),
                    "UI benchmark did not render the expected path, value and count");
            }
            double initial = await MeasureRefresh();
            CheckVisibleRow(0, names[0], 0, 1);
            Console.WriteLine($"WinUI: {paths} initial={initial:F2} ms (refresh, binding and layout/render dispatch)");
            async Task MeasureBatch(int size, bool evict, int previousUpdates)
            {
                double sum = 0, max = 0;
                for (int round = 1; round <= rounds; round++)
                {
                    // The first 200 paths are hot. Scroll to each untouched LRU batch before timing.
                    int index = evict ? updates + (round - 1) * size : 0;
                    if (evict)
                    {
                        table.ScrollIntoView(table.Items[index], Microsoft.UI.Xaml.Controls.ScrollIntoViewAlignment.Leading);
                        await Until(() => RowVisible(table, index), "Eviction batch did not scroll into view");
                    }
                    int value = previousUpdates + round;
                    BinaryPrimitives.WriteInt32BigEndian(arguments.AsSpan(4), value);
                    for (int i = index; i < index + size; i++)
                    {
                        if (evict) names[i] = $"/avatar/parameters/New{i:D4}";
                        router.Traffic.Record(port, 1, names[i], arguments);
                    }
                    double elapsed = await MeasureRefresh();
                    CheckVisibleRow(index, names[index], value, evict ? 1 : value + 1);
                    sum += elapsed;
                    max = Math.Max(max, elapsed);
                }
                Console.WriteLine($"  {size} {(evict ? "evictions" : "updates")} x {rounds}: mean={sum / rounds:F2} ms max={max:F2} ms");
            }
            await MeasureBatch(updates, false, 0);
            await MeasureBatch(50, false, rounds);
            await MeasureBatch(50, true, 0);
            return 0;
        }
        finally
        {
            window.ExitApplication();
            directory.Delete(recursive: true);
        }
    }
}
