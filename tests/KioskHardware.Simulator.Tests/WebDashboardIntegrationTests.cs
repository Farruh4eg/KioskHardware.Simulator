using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace KioskHardware.Simulator.Tests
{
    public sealed class WebDashboardIntegrationTests
    {
        [Fact]
        public async Task WebDashboard_ServesHtmlAndAllCoreApiEndpoints()
        {
            await using var app = KioskHardware.Simulator.Web.Program.BuildWebApplication(
                Array.Empty<string>(),
                builder => builder.WebHost.UseTestServer());
            await app.StartAsync();

            using var client = app.GetTestClient();

            // GET /
            var indexRes = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, indexRes.StatusCode);
            var html = await indexRes.Content.ReadAsStringAsync();
            Assert.Contains("Puloon LCDM-2000", html);
            Assert.Contains("Custom VKP80II", html);
            Assert.Contains("Wire Inspector", html);
            Assert.Contains("Concurrent Chaos Runner", html);

            // GET /api/state
            var stateRes = await client.GetAsync("/api/state");
            Assert.Equal(HttpStatusCode.OK, stateRes.StatusCode);
            using (var stateDoc = JsonDocument.Parse(await stateRes.Content.ReadAsStringAsync()))
            {
                Assert.Equal(42, stateDoc.RootElement.GetProperty("seed").GetInt32());
            }

            // POST /api/step
            var stepRes = await client.PostAsync("/api/step", null);
            Assert.Equal(HttpStatusCode.OK, stepRes.StatusCode);
            using (var stepDoc = JsonDocument.Parse(await stepRes.Content.ReadAsStringAsync()))
            {
                Assert.Equal(1, stepDoc.RootElement.GetProperty("currentStep").GetInt32());
                Assert.True(stepDoc.RootElement.GetProperty("recentWireFrames").GetArrayLength() > 0);
            }

            // POST /api/action/print-receipt
            var printRes = await client.PostAsync("/api/action/print-receipt", null);
            Assert.Equal(HttpStatusCode.OK, printRes.StatusCode);
            using (var printDoc = JsonDocument.Parse(await printRes.Content.ReadAsStringAsync()))
            {
                var snap = printDoc.RootElement.GetProperty("snapshot");
                Assert.True(snap.GetProperty("printer").GetProperty("printedJobsCount").GetInt32() >= 1);
                Assert.Contains("ЧЕК ОПЛАТЫ", snap.GetProperty("printer").GetProperty("lastReceiptText").GetString());
            }

            // POST /api/reset
            var resetBody = new StringContent(
                "{\"seed\":99,\"profile\":\"clean\"}",
                Encoding.UTF8,
                "application/json");
            var resetRes = await client.PostAsync("/api/reset", resetBody);
            Assert.Equal(HttpStatusCode.OK, resetRes.StatusCode);
            using (var resetDoc = JsonDocument.Parse(await resetRes.Content.ReadAsStringAsync()))
            {
                Assert.Equal(99, resetDoc.RootElement.GetProperty("seed").GetInt32());
                Assert.Equal("Clean", resetDoc.RootElement.GetProperty("profileName").GetString());
                Assert.Equal(0, resetDoc.RootElement.GetProperty("currentStep").GetInt32());
            }

            // POST /api/fuzz
            var fuzzBody = new StringContent(
                "{\"startSeed\":1,\"seeds\":25,\"steps\":20,\"profile\":\"harsh\"}",
                Encoding.UTF8,
                "application/json");
            var fuzzRes = await client.PostAsync("/api/fuzz", fuzzBody);
            Assert.Equal(HttpStatusCode.OK, fuzzRes.StatusCode);
            using (var fuzzDoc = JsonDocument.Parse(await fuzzRes.Content.ReadAsStringAsync()))
            {
                Assert.True(fuzzDoc.RootElement.GetProperty("passed").GetBoolean());
                Assert.True(fuzzDoc.RootElement.GetProperty("totalOperations").GetInt32() > 0);
                Assert.True(fuzzDoc.RootElement.GetProperty("faultBreakdown").GetProperty("chunkedRead").GetInt32() > 0);
            }

            // POST /api/scenarios/all
            var scRes = await client.PostAsync("/api/scenarios/all", null);
            Assert.Equal(HttpStatusCode.OK, scRes.StatusCode);
            using (var scDoc = JsonDocument.Parse(await scRes.Content.ReadAsStringAsync()))
            {
                Assert.Equal(11, scDoc.RootElement.GetArrayLength());
                foreach (var item in scDoc.RootElement.EnumerateArray())
                {
                    Assert.True(item.GetProperty("passed").GetBoolean());
                    Assert.True(item.GetProperty("snapshot").GetProperty("recentWireFrames").GetArrayLength() > 0);
                }
            }

            // GET /api/scripts
            var scriptsRes = await client.GetAsync("/api/scripts");
            Assert.Equal(HttpStatusCode.OK, scriptsRes.StatusCode);
            using (var scriptsDoc = JsonDocument.Parse(await scriptsRes.Content.ReadAsStringAsync()))
            {
                Assert.True(scriptsDoc.RootElement.GetArrayLength() >= 4);
            }

            // POST /api/script/run (passing)
            var passScriptBody = new StringContent(
                "{\"name\":\"smoke.kiosk\",\"script\":\"setup seed=11 upper=20 lower=20\\ndispense upper 2 expect=ok\\nassert upper_notes == 18\"}",
                Encoding.UTF8,
                "application/json");
            var passScriptRes = await client.PostAsync("/api/script/run", passScriptBody);
            Assert.Equal(HttpStatusCode.OK, passScriptRes.StatusCode);
            using (var passDoc = JsonDocument.Parse(await passScriptRes.Content.ReadAsStringAsync()))
            {
                Assert.True(passDoc.RootElement.GetProperty("passed").GetBoolean());
                Assert.Equal(3, passDoc.RootElement.GetProperty("steps").GetArrayLength());
            }

            // POST /api/script/run (failing assert reports exact line)
            var failScriptBody = new StringContent(
                "{\"name\":\"fail.kiosk\",\"script\":\"setup seed=11 upper=20 lower=20\\nassert upper_notes == 99\"}",
                Encoding.UTF8,
                "application/json");
            var failScriptRes = await client.PostAsync("/api/script/run", failScriptBody);
            Assert.Equal(HttpStatusCode.OK, failScriptRes.StatusCode);
            using (var failDoc = JsonDocument.Parse(await failScriptRes.Content.ReadAsStringAsync()))
            {
                Assert.False(failDoc.RootElement.GetProperty("passed").GetBoolean());
                Assert.Equal(2, failDoc.RootElement.GetProperty("failedLine").GetInt32());
            }

            // POST /api/fuzz/start (forever) -> 409 Conflict -> GET /api/fuzz/status -> POST /api/fuzz/stop
            var startBody = new StringContent(
                "{\"startSeed\":1,\"seeds\":0,\"steps\":20,\"profile\":\"harsh\",\"parallel\":2}",
                Encoding.UTF8,
                "application/json");
            var startRes = await client.PostAsync("/api/fuzz/start", startBody);
            Assert.Equal(HttpStatusCode.OK, startRes.StatusCode);

            var conflictBody = new StringContent(
                "{\"startSeed\":1,\"seeds\":10,\"steps\":20,\"profile\":\"harsh\",\"parallel\":1}",
                Encoding.UTF8,
                "application/json");
            var conflictRes = await client.PostAsync("/api/fuzz/start", conflictBody);
            Assert.Equal(HttpStatusCode.Conflict, conflictRes.StatusCode);

            await Task.Delay(80);
            var statusRes = await client.GetAsync("/api/fuzz/status");
            Assert.Equal(HttpStatusCode.OK, statusRes.StatusCode);
            using (var statusDoc = JsonDocument.Parse(await statusRes.Content.ReadAsStringAsync()))
            {
                Assert.True(statusDoc.RootElement.GetProperty("isRunning").GetBoolean());
                Assert.Equal(0, statusDoc.RootElement.GetProperty("targetSeeds").GetInt64());
            }

            var stopRes = await client.PostAsync("/api/fuzz/stop", null);
            Assert.Equal(HttpStatusCode.OK, stopRes.StatusCode);
            using (var stopDoc = JsonDocument.Parse(await stopRes.Content.ReadAsStringAsync()))
            {
                Assert.False(stopDoc.RootElement.GetProperty("isRunning").GetBoolean());
                Assert.True(stopDoc.RootElement.GetProperty("completedSeeds").GetInt64() > 0);
            }

            // POST /api/chaos/start (forever) -> 409 Conflict -> GET /api/chaos/status -> POST /api/chaos/stop
            var chaosStartBody = new StringContent(
                "{\"startSeed\":1,\"rounds\":0,\"roundMs\":120,\"profile\":\"harsh\"}",
                Encoding.UTF8,
                "application/json");
            var chaosStartRes = await client.PostAsync("/api/chaos/start", chaosStartBody);
            Assert.Equal(HttpStatusCode.OK, chaosStartRes.StatusCode);

            var chaosConflictBody = new StringContent(
                "{\"startSeed\":1,\"rounds\":5,\"roundMs\":120,\"profile\":\"harsh\"}",
                Encoding.UTF8,
                "application/json");
            var chaosConflictRes = await client.PostAsync("/api/chaos/start", chaosConflictBody);
            Assert.Equal(HttpStatusCode.Conflict, chaosConflictRes.StatusCode);

            await Task.Delay(80);
            var chaosStatusRes = await client.GetAsync("/api/chaos/status");
            Assert.Equal(HttpStatusCode.OK, chaosStatusRes.StatusCode);
            using (var chaosStatusDoc = JsonDocument.Parse(await chaosStatusRes.Content.ReadAsStringAsync()))
            {
                Assert.True(chaosStatusDoc.RootElement.GetProperty("isRunning").GetBoolean());
                Assert.Equal(0, chaosStatusDoc.RootElement.GetProperty("targetRounds").GetInt64());
            }

            var chaosStopRes = await client.PostAsync("/api/chaos/stop", null);
            Assert.Equal(HttpStatusCode.OK, chaosStopRes.StatusCode);
            using (var chaosStopDoc = JsonDocument.Parse(await chaosStopRes.Content.ReadAsStringAsync()))
            {
                Assert.False(chaosStopDoc.RootElement.GetProperty("isRunning").GetBoolean());
            }

            await app.StopAsync();
        }

        [Fact]
        public async Task Cli_TuiCommand_ExitsCleanlyInNonInteractiveMode()
        {
            var exitCode = await KioskHardware.Simulator.Cli.Program.Main(
                new[] { "tui", "--seed", "42", "--profile", "flaky" });
            Assert.Equal(0, exitCode);
        }
    }
}
