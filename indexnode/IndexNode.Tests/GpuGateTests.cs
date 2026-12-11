using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.92: GPU steps on a CUDA node take one process-wide lock; CPU steps and CPU nodes never wait.</summary>
public class GpuGateTests
{
    [Fact]
    public async Task Two_GPU_steps_on_cuda_run_one_at_a_time_and_cpu_steps_do_not_wait()
    {
        Assert.Null(await GpuGate.EnterAsync("cpu", "sscd", default));      // a CPU node: no lock
        Assert.Null(await GpuGate.EnterAsync("cuda", "centers", default));  // a step that never uses the card: no lock
        Assert.Null(await GpuGate.EnterAsync("cuda", "sscd", default));     // 0.13.98: sectioned steps take the lock in sections, not for the whole step
          Assert.Null(await GpuGate.EnterAsync("cuda", "clip", default));     // 2026-12-11: clip too (its handler takes a section)
        var prev = GpuGate.Unload; GpuGate.Unload = null;
        try
        {
            var first = await GpuGate.SectionAsync("cuda", "sscd", default); Assert.NotNull(first);
            var second = GpuGate.SectionAsync("cuda", "transcribe", default);
            await Task.Delay(100); Assert.False(second.IsCompleted);           // waits for the card
            first!.Dispose(); first.Dispose();                                  // a second Dispose releases nothing
            using var got = await second.WaitAsync(TimeSpan.FromSeconds(5)); Assert.NotNull(got);
            var third = GpuGate.EnterAsync("cuda", "dino", default); await Task.Delay(50); Assert.False(third.IsCompleted);   // a whole-step lock waits for a section too
            got!.Dispose(); (await third.WaitAsync(TimeSpan.FromSeconds(5)))!.Dispose();
            Assert.Null(GpuGate.SectionSync("cpu", "transcribe", default));   // a CPU node: no section lock
        }
        finally { GpuGate.Unload = prev; }
    }
    [Fact]
    public async Task The_actors_job_waits_for_the_card_and_its_end_releases_no_models()
    {
        // 2026-12-08: the actors job ran its r50 model outside the lock; the other lane's section end disposed the shared CUDA sessions under it and the node crashed (exit 139)
        int n = 0; var prev = GpuGate.Unload; GpuGate.Unload = () => n++;
        try
        {
            Assert.Null(await GpuGate.SectionAsync("cpu", "actors", default));   // a CPU node: no lock
            var upload = await GpuGate.SectionAsync("cuda", "sscd", default); Assert.NotNull(upload);
            var actors = GpuGate.SectionAsync("cuda", "actors", default);
            await Task.Delay(100); Assert.False(actors.IsCompleted);          // the other lane's section holds the card: the actors job waits
            upload!.Dispose(); Assert.Equal(1, n);                              // that section's end releases the models: nothing of the actors job is running yet
            var got = await actors.WaitAsync(TimeSpan.FromSeconds(5)); Assert.NotNull(got);
            var next = GpuGate.SectionAsync("cuda", "cast", default);
            await Task.Delay(100); Assert.False(next.IsCompleted);            // and while the actors job has the card no section starts (so none can end and unload)
            got!.Dispose(); Assert.Equal(1, n);                                 // actors is not a step whose models are released
            (await next.WaitAsync(TimeSpan.FromSeconds(5)))!.Dispose(); Assert.Equal(2, n);
        }
        finally { GpuGate.Unload = prev; }
    }

    [Fact]
    public void Models_are_released_after_a_GPU_step_on_a_cuda_node()
    {
        int n = 0; var prev = GpuGate.Unload; GpuGate.Unload = () => n++;
        try
        {
            GpuGate.AfterStep("cuda", "cast", 1); Assert.Equal(1, n);       // released
            GpuGate.AfterStep("cuda", "centers", 1); Assert.Equal(1, n);    // a step that never uses the card: nothing to release
            GpuGate.AfterStep("cuda", "sscd", 2); Assert.Equal(2, n);       // 0.13.96: two lanes too (every use of the card is under the lock)
            GpuGate.AfterStep("cpu", "sscd", 1); Assert.Equal(2, n);        // a CPU node: nothing more
        }
        finally { GpuGate.Unload = prev; }
    }
    [Fact]
    public void Each_step_runs_on_its_chosen_device_and_a_CPU_node_stays_on_the_CPU()
    {
        var chosen = StepDevice.Parse("sscd=cpu,frames=cuda");
        Assert.Equal("cpu", StepDevice.For("precheck", "cuda", null));     // CUDA defaults: the pre-check and frames on the CPU
        Assert.Equal("cpu", StepDevice.For("frames", "cuda", null));
        Assert.Equal("cuda", StepDevice.For("transcribe", "cuda", null));
        Assert.Equal("cpu", StepDevice.For("sscd", "cuda", chosen));        // the flag wins
        Assert.Equal("cuda", StepDevice.For("frames", "cuda", chosen));
        Assert.Equal("cpu", StepDevice.For("cast", "cpu", chosen));         // a CPU node never uses the card
        Assert.Equal("cuda", StepDevice.For("centers", "cuda", chosen));    // not a model step: the node's device
        Assert.Throws<ArgumentException>(() => StepDevice.Parse("centers=cpu"));
        Assert.Throws<ArgumentException>(() => StepDevice.Parse("sscd=gpu"));
        using (StepDevice.Use("cpu")) Assert.Equal("cpu", StepDevice.Current);
        Assert.Null(StepDevice.Current);
    }
    [Fact]
    public async Task A_GPU_phase_orders_the_steps_CPU_first_and_its_sections_take_no_lock()
    {
        Assert.Equal(["frames", "sscd", "transcribe", "ocrsubs", "cast", "centers", "thumbs", "sync"],
            GpuGate.PhaseOrder(["frames", "sscd", "centers", "thumbs", "transcribe", "ocrsubs", "cast", "sync"]));
        int n = 0; var prev = GpuGate.Unload; GpuGate.Unload = () => n++;
        try
        {
            using (var phase = await GpuGate.PhaseAsync("cuda", default))
            {
                Assert.NotNull(phase); GpuGate.SetInPhase(true);
                var other = GpuGate.SectionAsync("cuda", "sscd", default);   // inside the phase: no wait (the phase holds the lock)
                Assert.True(other.IsCompleted); (await other)!.Dispose(); Assert.Equal(1, n);   // its models are still released at the section's end
                Assert.Null(await GpuGate.EnterAsync("cuda", "clip", default));
                GpuGate.SetInPhase(false);
            }
            using var after = await GpuGate.SectionAsync("cuda", "cast", default).WaitAsync(TimeSpan.FromSeconds(5));   // the phase gave the lock back
            Assert.NotNull(after);
        }
        finally { GpuGate.Unload = prev; GpuGate.SetInPhase(false); }
    }
}
