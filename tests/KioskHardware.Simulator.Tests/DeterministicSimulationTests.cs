using System;
using System.Linq;
using System.Threading.Tasks;
using KioskHardware.Simulator.Diagnostics;
using KioskHardware.Simulator.Faults;
using KioskHardware.Simulator.Simulation;
using Xunit;

namespace KioskHardware.Simulator.Tests
{
    public sealed class DeterministicSimulationTests
    {
        [Fact]
        public async Task Fuzz_200Seeds_FlakyProfile_HoldsAllInvariants()
        {
            var batch = await SimulationRunner.RunBatchAsync(
                startSeed: 1,
                seedCount: 200,
                stepsPerSeed: 35,
                profile: FaultProfile.Flaky);

            Assert.Equal(200, batch.SeedCount);
            Assert.True(batch.TotalOperations >= 4000);
            Assert.True(batch.TotalFaultsInjected > 0);
            Assert.True(batch.TotalInvariantChecks > 0);
        }

        [Fact]
        public async Task Fuzz_200Seeds_HarshProfile_HoldsAllInvariants_AndTriggersAllNineFaultKinds()
        {
            var batch = await SimulationRunner.RunBatchAsync(
                startSeed: 1,
                seedCount: 200,
                stepsPerSeed: 35,
                profile: FaultProfile.Harsh);

            Assert.Equal(200, batch.SeedCount);
            Assert.True(batch.TotalOperations >= 4000);
            Assert.True(batch.TotalFaultsInjected > 0);
            Assert.True(batch.TotalInvariantChecks > 0);

            foreach (FaultKind kind in Enum.GetValues(typeof(FaultKind)))
            {
                var count = batch.FaultBreakdown.GetCount(kind);
                Assert.True(count > 0, $"Expected fault kind '{kind}' to trigger at least once in 200 Harsh seeds, but count was 0.");
            }
        }

        [Theory]
        [InlineData(7)]
        [InlineData(42)]
        [InlineData(1337)]
        public async Task Replay_SameSeed_ProducesBitIdenticalDigestAndPhysicalState(int seed)
        {
            var run1 = await SimulationRunner.RunSeedAsync(seed, steps: 35, FaultProfile.Harsh, recordTrace: true);
            var run2 = await SimulationRunner.RunSeedAsync(seed, steps: 35, FaultProfile.Harsh, recordTrace: true);

            Assert.Equal(run1.TraceDigest, run2.TraceDigest);
            Assert.Equal(run1.OperationsExecuted, run2.OperationsExecuted);
            Assert.Equal(run1.FaultsInjected, run2.FaultsInjected);
            Assert.Equal(run1.AcceptedBills, run2.AcceptedBills);
            Assert.Equal(run1.AcceptedBillsAmount, run2.AcceptedBillsAmount);
            Assert.Equal(run1.AcceptedCoins, run2.AcceptedCoins);
            Assert.Equal(run1.DispensedUpper, run2.DispensedUpper);
            Assert.Equal(run1.DispensedLower, run2.DispensedLower);
            Assert.Equal(run1.RejectTrayNotes, run2.RejectTrayNotes);
            Assert.Equal(run1.PrintedJobs, run2.PrintedJobs);
            Assert.Equal(run1.IsCashoutLockedAtEnd, run2.IsCashoutLockedAtEnd);
        }

        [Fact]
        public void NegativeTest_CassetteBalanceTamper_ThrowsKioskInvariantViolationWithSeedAndStep()
        {
            using var _ = new DisposableSyncWrapper(new SimulatedKiosk(seed: 701, FaultProfile.Clean, initialUpperNotes: 20, initialLowerNotes: 20));
            var kiosk = _.Kiosk;
            kiosk.SetStep(4);
            kiosk.DispenserDevice.TamperCassetteNotesForNegativeTest(-1, 0);

            var ex = Assert.Throws<KioskInvariantViolationException>(() => kiosk.VerifyAllInvariants(701, 4));
            Assert.Equal(701, ex.Seed);
            Assert.Equal(4, ex.Step);
            Assert.Equal("ConservationOfCash", ex.InvariantName);
        }

        [Fact]
        public async Task NegativeTest_IgnoredUnknownCashPosition_ThrowsKioskInvariantViolationWithSeedAndStep()
        {
            await using var kiosk = new SimulatedKiosk(seed: 702, FaultProfile.Clean, initialUpperNotes: 20, initialLowerNotes: 20);
            await kiosk.ConnectAllAsync();
            kiosk.SetStep(7);
            kiosk.EnforceFailClosedPolicy = false;
            kiosk.DispenserDevice.StallOnNextDispenseAfterMovingNotes = true;

            await kiosk.DispenseUpperAsync(2);

            var ex = Assert.Throws<KioskInvariantViolationException>(() => kiosk.VerifyAllInvariants(702, 7));
            Assert.Equal(702, ex.Seed);
            Assert.Equal(7, ex.Step);
            Assert.Equal("FailClosedUnknownCashPosition", ex.InvariantName);
        }

        [Fact]
        public async Task WireTap_WhenEnabled_CapturesTxRxAndFaultFrames_AndSnapshotCoversAllFiveDevices()
        {
            await using var kiosk = new SimulatedKiosk(seed: 42, FaultProfile.Clean, initialUpperNotes: 50, initialLowerNotes: 50, initialPaperLines: 60);
            var tap = kiosk.EnableWireTap(200);
            await kiosk.ConnectAllAsync();

            kiosk.SetStep(1);
            await kiosk.DispenseUpperAsync(1);
            await kiosk.ProcessBillFlowAsync(0x03);
            await kiosk.ProcessCoinInsertionAsync(0x02);
            await kiosk.CheckModemAsync(sendUssd: true, switchSim: false);

            var receipt = new KioskHardware.EscPos.EscPosReceiptBuilder()
                .Initialize()
                .SelectCodePage(KioskHardware.EscPos.EscPosCodePage.Pc866)
                .Line("ЧЕК №1")
                .QrCode("https://example.invalid/1")
                .Cut(KioskHardware.EscPos.EscPosCutMode.Partial)
                .Vkp80PresenterEject()
                .Build();
            await kiosk.Printer.PrintAsync(receipt);

            kiosk.DispenserDevice.StallOnNextDispenseAfterMovingNotes = true;
            await kiosk.DispenseLowerAsync(1);

            var snapshot = kiosk.CaptureSnapshot(maxWireFrames: 200, maxTraceEntries: 50);

            var recent = tap.GetRecent(200);
            Assert.Contains(recent, f => f.Direction == WireDirection.Tx);
            Assert.Contains(recent, f => f.Direction == WireDirection.Rx);
            Assert.Contains(recent, f => f.Direction == WireDirection.Fault);

            Assert.Equal(42, snapshot.Seed);
            Assert.Equal(49, snapshot.Puloon.UpperCassetteNotes);
            Assert.True(snapshot.Puloon.IsCashoutLocked);
            Assert.Equal(1, snapshot.CashCode.StackBoxCount);
            Assert.Equal(1, snapshot.CcTalk.TotalCoinsInserted);
            Assert.Equal("*100#", snapshot.Modem.LastUssdCode);
            Assert.Contains("ЧЕК №1", snapshot.Printer.LastReceiptText);
            Assert.Contains("[QR: https://example.invalid/1]", snapshot.Printer.LastReceiptText);
        }

        private sealed class DisposableSyncWrapper : IDisposable
        {
            public SimulatedKiosk Kiosk { get; }

            public DisposableSyncWrapper(SimulatedKiosk kiosk) => Kiosk = kiosk;

            public void Dispose() => Kiosk.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
