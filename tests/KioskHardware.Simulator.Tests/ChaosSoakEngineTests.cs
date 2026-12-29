using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KioskHardware.Simulator.Faults;
using KioskHardware.Simulator.Simulation;
using Xunit;

namespace KioskHardware.Simulator.Tests
{
    public sealed class ChaosSoakEngineTests
    {
        [Fact]
        public async Task ChaosSoak_FiveRoundsHarsh_CompletesWithZeroFailuresAndWritesProgressJson()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"kh_chaos_ok_{Guid.NewGuid():N}");
            try
            {
                var engine = new ChaosSoakEngine(new ChaosSoakOptions
                {
                    StartSeed = 1,
                    TotalRounds = 5,
                    RoundDurationMs = 150,
                    WatchdogTimeoutMs = 10000,
                    Profile = FaultProfile.Harsh,
                    OutputDirectory = tempDir,
                    CheckpointInterval = TimeSpan.FromMilliseconds(250)
                });

                var progress = await engine.RunAsync();

                Assert.False(progress.IsRunning);
                Assert.Equal(5, progress.CompletedRounds);
                Assert.Equal(5, progress.TargetRounds);
                Assert.Equal(0, progress.FailedRounds);
                Assert.Equal(0, progress.WireInterleavings);
                Assert.Equal(0, progress.Deadlocks);
                Assert.Equal(0, progress.InvariantFailures);
                Assert.Equal(0, progress.UnexpectedExceptions);
                Assert.True(progress.TotalOps > 0);

                var checkpointPath = Path.Combine(tempDir, "progress.json");
                Assert.True(File.Exists(checkpointPath));
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(checkpointPath));
                Assert.Equal(5, doc.RootElement.GetProperty("completedRounds").GetInt64());
                Assert.False(doc.RootElement.GetProperty("isRunning").GetBoolean());
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public async Task ChaosSoak_ForeverMode_StopsCleanlyOnCancellation()
        {
            var engine = new ChaosSoakEngine(new ChaosSoakOptions
            {
                StartSeed = 1,
                TotalRounds = 0,
                RoundDurationMs = 100,
                WatchdogTimeoutMs = 10000,
                Profile = FaultProfile.Harsh
            });

            using var cts = new CancellationTokenSource();
            var runTask = engine.RunAsync(cts.Token);

            await Task.Delay(250);
            cts.Cancel();
            var progress = await runTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(progress.IsRunning);
            Assert.Equal(0, progress.TargetRounds);
            Assert.True(progress.CompletedRounds >= 1);
            Assert.Equal(0, progress.FailedRounds);
        }

        [Fact]
        public async Task ChaosSoak_ArtificialInvariantViolation_DumpsWireFramesAndLogAndContinues()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"kh_chaos_fail_{Guid.NewGuid():N}");
            try
            {
                var engine = new ChaosSoakEngine(new ChaosSoakOptions
                {
                    StartSeed = 200,
                    TotalRounds = 3,
                    RoundDurationMs = 100,
                    WatchdogTimeoutMs = 10000,
                    Profile = FaultProfile.Harsh,
                    StopOnFirstFailure = false,
                    OutputDirectory = tempDir,
                    PostRoundHook = (round, seed, _, _) =>
                    {
                        if (round == 2)
                        {
                            throw new KioskInvariantViolationException(
                                "CashInAccounting",
                                (int)seed,
                                (int)round,
                                "Synthetic chaos invariant failure for wire-frame dump verification.");
                        }

                        return Task.CompletedTask;
                    }
                });

                var progress = await engine.RunAsync();

                Assert.Equal(3, progress.CompletedRounds);
                Assert.Equal(1, progress.FailedRounds);
                Assert.Equal(1, progress.InvariantFailures);
                Assert.Single(progress.RecentFailures);
                Assert.Equal(2, progress.RecentFailures[0].Round);
                Assert.Equal(201, progress.RecentFailures[0].Seed);

                var dumpPath = Path.Combine(tempDir, "fail_chaos_round_2_seed_201.txt");
                var logPath = Path.Combine(tempDir, "chaos-failures.log");
                Assert.True(File.Exists(dumpPath));
                Assert.True(File.Exists(logPath));

                var dumpText = await File.ReadAllTextAsync(dumpPath);
                Assert.Contains("CashInAccounting", dumpText);
                Assert.Contains("Wire Frames", dumpText);
                Assert.True(dumpText.Contains("[Tx]") || dumpText.Contains("[Rx]"), "Expected captured TX/RX wire frames in dump.");

                var logText = await File.ReadAllTextAsync(logPath);
                Assert.Contains("round=2", logText);
                Assert.Contains("seed=201", logText);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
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
