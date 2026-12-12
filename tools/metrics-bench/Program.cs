using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

// Each build is measured in a separate process. Only synthetic rollout paths are passed
// to TokenLogMonitor. No desktop app, tray, real session store, or IPC connection is needed.
internal sealed class MetricsBench : IDisposable
{
    const string ThreadId = "00000000-0000-4000-8000-000000000001";
    const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("statusbar-bench-");
    readonly string log;
    readonly IDisposable monitor;
    readonly Func<object?> poll;
    readonly Func<object?>? metrics;
    readonly Func<object, long> output;
    readonly Func<object, double?> tps;
    readonly AutoResetEvent changed = new(false);
    readonly EventInfo? signal;
    readonly Action notify;
    readonly string version;
    readonly Dictionary<long, int> expected = [];
    int sequence;
    long cumulative;
    int signals;

    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);

    internal MetricsBench(string path)
    {
        var assembly = Assembly.LoadFrom(Path.GetFullPath(path));
        version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        var type = assembly.GetType("CodexStatusbar.TokenLogMonitor", true)!;
        var snapshot = assembly.GetType("CodexStatusbar.TokenSnapshot", true)!;
        log = Path.Combine(temp.FullName, "rollout-" + ThreadId + ".jsonl");
        string head = JsonSerializer.Serialize(new {type="session_meta", payload=new {originator="Codex Desktop",id=ThreadId}});
        // Cover a full 64 KiB head probe even at the first sample.
        string filler = JsonSerializer.Serialize(new {type="event_msg", payload=new {type="thread_settings_applied", padding=new string('x', 73728)}});
        File.WriteAllLines(log, [head, filler, Prepare().TrimEnd()]);
        monitor = (IDisposable)Activator.CreateInstance(type, temp.FullName, Path.Combine(temp.FullName,"unused.sqlite"))!;
        type.GetProperty("PreferredThreadId")!.SetValue(monitor,ThreadId);
        var method = type.GetMethod("Poll",AnyInstance)!;
        var args = method.GetParameters().Select(p => Expression.Default(p.ParameterType)).ToArray();
        poll = Expression.Lambda<Func<object?>>(Expression.Call(Expression.Constant(monitor),method,args)).Compile();
        var item = Expression.Parameter(typeof(object));
        Func<object,T> Getter<T>(string name) => Expression.Lambda<Func<object,T>>(
            Expression.Property(Expression.Convert(item,snapshot),name),item).Compile();
        output = Getter<long>("OutputTokens");
        tps = Getter<double?>("Tps");
        signal = type.GetEvent("ActiveLogChanged",AnyInstance);
        notify = () => {
            Interlocked.Increment(ref signals);
            try { changed.Set(); } catch (ObjectDisposedException) { }
        };
        if (signal is not null)
        {
            metrics = type.GetMethod("PollMetrics",AnyInstance)!.CreateDelegate<Func<object?>>(monitor);
            signal.GetAddMethod(true)!.Invoke(monitor,[notify]);
        }
        Verify(poll(),cumulative);
    }

    string Prepare()
    {
        // One completed 1-second model item per synthetic turn. The known output count
        // alternates so stale speed samples cannot pass the correctness check.
        var n = ++sequence;
        var turn_id = "turn-" + n;
        int delta = 80 + n % 71;
        cumulative += delta;
        expected.Add(cumulative,delta);
        object Usage(long input,long tokens) => new {
            input_tokens=input, cached_input_tokens=input/2, output_tokens=tokens,
            total_tokens=input+tokens, reasoning_output_tokens=0, cache_write_input_tokens=0 };
        object Event(object payload) => new { type="event_msg", payload };
        var total = Usage(2000L*n,cumulative);
        object[] lines = [
            Event(new {type="task_started",turn_id}),
            Event(new {type="item_completed",turn_id,item=new {type="AgentMessage",id=turn_id},
                started_at_ms=1_800_000_000_000L+2000L*n, completed_at_ms=1_800_000_001_000L+2000L*n}),
            new {type="token_usage_record",payload=new {thread_id=ThreadId,turn_id,response_id=turn_id,
                usage=Usage(2000,delta),thread_token_usage=total,turn_token_usage=total}},
            Event(new {type="task_complete",turn_id,duration_ms=1100,time_to_first_token_ms=100})
        ];
        return string.Join('\n',lines.Select(o=>JsonSerializer.Serialize(o)))+'\n';
    }

    void Verify(object? snap, long target)
    {
        if (snap is null || output(snap)!=target || tps(snap) is not double rate ||
            !double.IsFinite(rate) || Math.Abs(rate-expected[target])>0.01)
            throw new InvalidOperationException($"Expected {target} cumulative tokens at {expected[target]} tok/s. Got " +
                (snap is null ? "null" : $"{output(snap)} tokens at {tps(snap)} tok/s"));
    }

    object Work(string mode,int count)
    {
        bool append = mode=="append";
        long initial = cumulative;
        var records = append ? Enumerable.Range(0,count).Select(_=>(data:Encoding.UTF8.GetBytes(Prepare()),target:cumulative)).ToArray() : null;
        using var file = new FileStream(log,FileMode.Append,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete);
        using var self = Process.GetCurrentProcess();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var cpu = self.TotalProcessorTime;
        long alloc=0, ticks=0;
        ulong cycles=0;
        var thread=GetCurrentThread();
        var timer=Stopwatch.StartNew();
        for (int i=0;i<count;i++)
        {
            if (records is not null) { file.Write(records[i].data); file.Flush(); }
            long before = GC.GetAllocatedBytesForCurrentThread();
            QueryThreadCycleTime(thread,out var c0);
            var start = Stopwatch.GetTimestamp();
            var snap = poll();
            ticks += Stopwatch.GetTimestamp()-start;
            QueryThreadCycleTime(thread,out var c1);
            cycles += c1-c0;
            alloc += GC.GetAllocatedBytesForCurrentThread()-before;
            Verify(snap, records is null ? initial : records[i].target);
        }
        self.Refresh();
        return new {mode,count,cpu_ms=(self.TotalProcessorTime-cpu).TotalMilliseconds,
            wall_ms=timer.Elapsed.TotalMilliseconds, read_us_per_poll=1e6*ticks/Stopwatch.Frequency/count,
            reader_bytes_per_poll=alloc/count,reader_cycles_per_poll=cycles/(ulong)count};
    }

    // A single worker waits for change notifications. Its producer writes synthetic
    // records on a fixed schedule. A 350 ms tick is always available as a fallback.
    object Timed(string mode,int[] offsets)
    {
        var records = offsets.Select(ms=>(ms,data:Prepare(),target:cumulative)).ToArray();
        var first = records[0].target;
        var times = new long[records.Length];
        var ids = records.Select((r,i)=>(r.target,i)).ToDictionary(x=>x.target,x=>x.i);
        var clock = Stopwatch.StartNew();
        var snapshots = new Dictionary<int,double>();
        Thread.Sleep(40);
        // A notification for the last write in a prior phase might still be pending.
        // Consume its dirty flag before resetting the wait handle, so the first write
        // in this phase can raise its own notification.
        _ = poll();
        changed.Reset();
        signals=0;
        clock.Restart();
        var writer = Task.Run(() => {
            for (int i=0;i<records.Length;i++)
            {
                var r=records[i];
                var remaining = (int)Math.Round(r.ms-clock.Elapsed.TotalMilliseconds);
                if (remaining>0) Thread.Sleep(remaining);
                Volatile.Write(ref times[i],clock.ElapsedTicks);
                File.AppendAllText(log,r.data);
            }
        });
        int next=350, reads=0, wakes=0;
        int limit=offsets[^1]+1800;
        while(clock.ElapsedMilliseconds<limit && !snapshots.ContainsKey(records.Length-1))
        {
            var left = Math.Max(0,next-(int)clock.ElapsedMilliseconds);
            bool wake = changed.WaitOne(left);
            object? snap;
            if (wake && metrics is not null)
            {
                wakes++;
                snap=metrics();
            }
            else
            {
                next+=350;
                snap=poll();
            }
            reads++;
            if (snap is null || output(snap)<first) continue;
            var seen = clock.ElapsedTicks;
            int index=ids[output(snap)];
            Verify(snap,records[index].target);
            snapshots.TryAdd(index,Math.Round(1000d*(seen-Volatile.Read(ref times[index]))/Stopwatch.Frequency,3));
        }
        writer.GetAwaiter().GetResult();
        if (!snapshots.ContainsKey(records.Length-1)) throw new Exception("Final sample was not observed");
        var t = snapshots.Values.Order().ToArray();
        return new {mode,writes=offsets.Length,observed=t.Length,signals,wakes,reads,
            median_ms=(t[t.Length/2]+t[(t.Length-1)/2])/2, p95_ms=t[(int)Math.Ceiling(t.Length*.95)-1],max_ms=t[^1],raw_ms=snapshots.Values};
    }

    public void Dispose()
    {
        signal?.GetRemoveMethod(true)?.Invoke(monitor,[notify]);
        monitor.Dispose();
        changed.Dispose();
        File.Delete(log);
        temp.Delete();
    }

    static void Main(string[] args)
    {
        using var test = new MetricsBench(args.Single());
        Console.WriteLine(JsonSerializer.Serialize(new{test.version,eventDriven=test.signal is not null}));
        for(int n=0;n<12;n++)test.Verify(test.poll(),test.cumulative);
        foreach(string mode in new[]{"idle","append"})
        {
            _ = test.Work(mode,32);
            Console.WriteLine(JsonSerializer.Serialize(test.Work(mode,mode=="idle"?2048:512)));
        }
        Console.WriteLine(JsonSerializer.Serialize(test.Timed("single",new[]{35,155,290,95,240,60,185,305,110,205,270,130}.Select((x,i)=>x+350*i).ToArray())));
        Console.WriteLine(JsonSerializer.Serialize(test.Timed("burst",Enumerable.Range(1,30).Select(i=>i*80).ToArray())));
    }
}
