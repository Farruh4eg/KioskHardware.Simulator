using System.Threading.Tasks;
using KioskHardware.Simulator.Simulation;
using Xunit;

namespace KioskHardware.Simulator.Tests
{
    public sealed class RealWorldScenarioTests
    {
        [Fact]
        public async Task Scenario1_DualDispenseTimeoutAndStall_SendsOnceLocksAndAllowsCashIn()
        {
            var result = await RealWorldScenarios.RunScenario1DualDispenseTimeoutAndStallAsync();
            Assert.True(result.Passed, result.Summary);
        }

        [Fact]
        public async Task Scenario2_PickUpErrorLocks_CleanUpperBillEndDoesNotLock()
        {
            var result = await RealWorldScenarios.RunScenario2PickUpErrorVsCleanBillEndAsync();
            Assert.True(result.Passed, result.Summary);
        }

        [Fact]
        public async Task Scenario3_CashCodeShortIdentifyAndEscrowDirectReturn_NoDeadlockAndExactBalance()
        {
            var result = await RealWorldScenarios.RunScenario3CashCodeShortIdentifyAndEscrowReturnAsync();
            Assert.True(result.Passed, result.Summary);
        }

        [Fact]
        public async Task Scenario4_ModemUsbDisconnectDuringUssdAndClose_ReleasesLockAndExcludesBusyPorts()
        {
            var result = await RealWorldScenarios.RunScenario4ModemUsbDisconnectAndPortExclusionAsync();
            Assert.True(result.Passed, result.Summary);
        }

        [Fact]
        public async Task Scenario5_Vkp80PaperLifecycleAndPresenter_TracksNearEndOutAndRecovery()
        {
            var result = await RealWorldScenarios.RunScenario5Vkp80PaperLifecycleAndPresenterAsync();
            Assert.True(result.Passed, result.Summary);
        }
    }
}
