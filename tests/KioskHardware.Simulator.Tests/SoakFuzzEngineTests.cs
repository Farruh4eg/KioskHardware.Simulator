using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.Simulator.Faults;
using KioskHardware.Simulator.Simulation;
using Xunit;

namespace KioskHardware.Simulator.Tests
{
    public sealed class SoakFuzzEngineTests
    {
        [Fact]
        public async Task SoakFuzz_500Seeds_Parallel_CompletesAllWithZeroFailuresAndWritesProgressJson()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"kh_soak_ok_{Guid.NewGuid():N}");
            try
            {
                var engine = new SoakFuzzEngine(new SoakFuzzOptions
                {
                    StartSeed = 1,
                    TotalSeeds = 500,
                    StepsPerSeed = 25,
                    Profile = FaultProfile.Harsh,
                    DegreeOfParallelism = Math.Max(2, Math.Min(4, Environment.ProcessorCount)),
                    OutputDirectory = tempDir,
                    CheckpointInterval = TimeSpan.FromMilliseconds(200)
                });

                var progress = await engine.RunAsync();

                Assert.False(progress.IsRunning);
                Assert.Equal(500, progress.CompletedSeeds);
                Assert.Equal(500, progress.TargetSeeds);
                Assert.Equal(0, progress.FailedSeedsCount);
                Assert.True(progress.TotalOps > 5000);
                Assert.True(progress.TotalFaults > 0);
                Assert.True(progress.TotalInvariants > 0);
                Assert.True(progress.SeedsPerSec > 0);

                var checkpointPath = Path.Combine(tempDir, "progress.json");
                Assert.True(File.Exists(checkpointPath));
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(checkpointPath));
                Assert.Equal(500, doc.RootElement.GetProperty("completedSeeds").GetInt64());
                Assert.False(doc.RootElement.GetProperty("isRunning").GetBoolean());
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public async Task SoakFuzz_ForeverMode_StopsCleanlyUnder300MsOnCancellation()
        {
            var engine = new SoakFuzzEngine(new SoakFuzzOptions
            {
                StartSeed = 1,
                TotalSeeds = 0, // forever
                StepsPerSeed = 20,
                Profile = FaultProfile.Flaky,
                DegreeOfParallelism = 2
            });

            using var cts = new CancellationTokenSource();
            var runTask = engine.RunAsync(cts.Token);

            await Task.Delay(80);
            var stopSw = Stopwatch.StartNew();
            cts.Cancel();
            var progress = await runTask;
            stopSw.Stop();

            Assert.True(stopSw.ElapsedMilliseconds < 300, $"Expected clean stop under 300ms, took {stopSw.ElapsedMilliseconds}ms.");
            Assert.False(progress.IsRunning);
            Assert.Equal(0, progress.TargetSeeds);
            Assert.True(progress.CompletedSeeds > 0);
            Assert.Equal(0, progress.FailedSeedsCount);
        }

        [Fact]
        public async Task SoakFuzz_FailingSeed_DumpsFailSeedTxtAndFailuresLogAndContinues()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"kh_soak_fail_{Guid.NewGuid():N}");
            try
            {
                var engine = new SoakFuzzEngine(new SoakFuzzOptions
                {
                    StartSeed = 100,
                    TotalSeeds = 10,
                    StepsPerSeed = 15,
                    Profile = FaultProfile.Harsh,
                    DegreeOfParallelism = 2,
                    StopOnFirstFailure = false,
                    OutputDirectory = tempDir,
                    CustomSeedExecutor = (seed, _, _, _) =>
                    {
                        if (seed == 103)
                        {
                            throw new KioskInvariantViolationException(
                                "ConservationOfCash",
                                (int)seed,
                                7,
                                "Synthetic soak failure for disk dump verification.");
                        }

                        return Task.FromResult(new SoakSeedOutcome(10, 2, 30, FaultBreakdown.Empty));
                    }
                });

                var progress = await engine.RunAsync();

                Assert.Equal(10, progress.CompletedSeeds);
                Assert.Equal(1, progress.FailedSeedsCount);
                Assert.Single(progress.RecentFailures);
                Assert.Equal(103, progress.RecentFailures[0].Seed);

                var dumpPath = Path.Combine(tempDir, "fail_seed_103.txt");
                var logPath = Path.Combine(tempDir, "failures.log");
                Assert.True(File.Exists(dumpPath));
                Assert.True(File.Exists(logPath));

                var dumpText = await File.ReadAllTextAsync(dumpPath);
                Assert.Contains("replay --seed 103 --steps 15 --profile harsh", dumpText);
                Assert.Contains("ConservationOfCash", dumpText);

                var logText = await File.ReadAllTextAsync(logPath);
                Assert.Contains("seed=103", logText);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void DurationParser_ParsesCommonUnitsAndRejectsInvalid()
        {
            Assert.Equal(TimeSpan.FromSeconds(30), SoakDurationParser.Parse("30s"));
            Assert.Equal(TimeSpan.FromMinutes(10), SoakDurationParser.Parse("10m"));
            Assert.Equal(TimeSpan.FromHours(8), SoakDurationParser.Parse("8h"));
            Assert.Equal(TimeSpan.FromDays(1), SoakDurationParser.Parse("1d"));
            Assert.Throws<ArgumentException>(() => SoakDurationParser.Parse("bad"));
            Assert.Throws<ArgumentException>(() => SoakDurationParser.Parse("-5s"));
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
