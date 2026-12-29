using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using KioskHardware.Simulator.Dsl;
using Xunit;

namespace KioskHardware.Simulator.Tests
{
    public sealed class ScenarioDslTests
    {
        [Fact]
        public async Task BuiltInScenarios_AllScriptsPass()
        {
            var scripts = KioskScenarioCatalog.DiscoverBuiltInScripts();
            Assert.True(scripts.Count >= 4, $"Expected at least 4 built-in .kiosk scripts, found {scripts.Count}.");

            foreach (var script in scripts)
            {
                var result = await KioskScriptRunner.RunTextAsync(script.Content, script.Name);
                Assert.True(result.Passed, $"{script.Name} failed at line {result.FailedLine}: {result.ErrorMessage}");
                Assert.False(result.IsParseError);
                Assert.NotEmpty(result.Steps);
                Assert.NotNull(result.Snapshot);
            }
        }

        [Fact]
        public void Parser_UnknownCommand_ThrowsWithExactLineNumber()
        {
            var script = "# header\nsetup seed=1\n\nbogus_cmd 123\n";
            var ex = Assert.Throws<KioskScriptParseException>(() => KioskScriptParser.Parse(script));
            Assert.Equal(4, ex.LineNumber);
            Assert.Contains("bogus_cmd", ex.Message);
        }

        [Fact]
        public void Parser_UnclosedParallel_ThrowsWithExactOpeningLineNumber()
        {
            var script = "setup seed=1\nparallel\n  puloon status\n  modem ping\n";
            var ex = Assert.Throws<KioskScriptParseException>(() => KioskScriptParser.Parse(script));
            Assert.Equal(2, ex.LineNumber);
            Assert.Contains("Unclosed", ex.Message);
        }

        [Fact]
        public void Parser_NestedParallelAndSetupInsideParallel_ThrowWithExactLineNumber()
        {
            var nested = "parallel\n  parallel\n    puloon status\n  end\nend\n";
            var ex1 = Assert.Throws<KioskScriptParseException>(() => KioskScriptParser.Parse(nested));
            Assert.Equal(2, ex1.LineNumber);

            var setupInside = "parallel\n  puloon status\n  setup seed=7\nend\n";
            var ex2 = Assert.Throws<KioskScriptParseException>(() => KioskScriptParser.Parse(setupInside));
            Assert.Equal(3, ex2.LineNumber);
        }

        [Fact]
        public void Parser_InvalidAssertSyntaxAndMetric_ThrowsWithExactLineNumber()
        {
            var badMetric = "setup\nassert unknown_metric == 1\n";
            var ex1 = Assert.Throws<KioskScriptParseException>(() => KioskScriptParser.Parse(badMetric));
            Assert.Equal(2, ex1.LineNumber);

            var badOp = "setup\nassert locked > true\n";
            var ex2 = Assert.Throws<KioskScriptParseException>(() => KioskScriptParser.Parse(badOp));
            Assert.Equal(2, ex2.LineNumber);

            var badArgs = "setup\nassert locked ==\n";
            var ex3 = Assert.Throws<KioskScriptParseException>(() => KioskScriptParser.Parse(badArgs));
            Assert.Equal(2, ex3.LineNumber);
        }

        [Fact]
        public async Task Runner_FailedAssert_ReturnsPassedFalseWithExactLineAndExpectedActual()
        {
            var script = "setup seed=5 upper=20 lower=20\ndispense upper 3 expect=ok\nassert upper_notes == 10\n";
            var result = await KioskScriptRunner.RunTextAsync(script, "fail_assert.kiosk");

            Assert.False(result.Passed);
            Assert.False(result.IsParseError);
            Assert.Equal(3, result.FailedLine);
            Assert.Contains("Line 3:", result.ErrorMessage);
            Assert.Contains("10", result.ErrorMessage);
            Assert.Contains("17", result.ErrorMessage);
        }

        [Fact]
        public async Task Runner_DeviceTargetedFaultAndClear_AppliesAndClearsCleanly()
        {
            var script = string.Join("\n",
                "setup seed=99 profile=clean upper=20 lower=20",
                "fault puloon stall=100%",
                "dispense upper 1 expect=error",
                "assert locked == true",
                "fault clear",
                "powercycle puloon",
                "unlock_cashout",
                "dispense upper 1 expect=ok",
                "assert locked == false",
                "assert invariants == ok");

            var result = await KioskScriptRunner.RunTextAsync(script, "fault_clear.kiosk");
            Assert.True(result.Passed, result.ErrorMessage);
        }

        [Fact]
        public async Task Cli_ScriptAll_ReturnsZeroExitCode()
        {
            var exitCode = await KioskHardware.Simulator.Cli.Program.Main(new[] { "script", "--all" });
            Assert.Equal(0, exitCode);
        }

        [Fact]
        public async Task Runner_TimeoutAfterAckOnPuloon_FailsWithNotAcceptableResponseAndRecoversAfterClear()
        {
            var script = string.Join("\n",
                "setup seed=77 profile=clean upper=20 lower=20",
                "fault puloon timeout_after_ack=100%",
                "dispense dual 2 2 expect=error",
                "assert locked == true",
                "assert last_status == NotAcceptableResponse",
                "fault clear",
                "puloon status",
                "assert last_ok == true",
                "assert invariants == ok");

            var result = await KioskScriptRunner.RunTextAsync(script, "timeout_after_ack.kiosk");
            Assert.True(result.Passed, result.ErrorMessage);
        }

        [Fact]
        public async Task DocsDslMarkdown_AllKioskCodeBlocks_ParseAndPassRunner()
        {
            var docPath = FindDocsDslPath();
            Assert.NotNull(docPath);

            var markdown = await File.ReadAllTextAsync(docPath!);
            var matches = Regex.Matches(markdown, "```kiosk\\r?\\n(.*?)```", RegexOptions.Singleline);
            Assert.True(matches.Count >= 3, $"Expected at least 3 ```kiosk blocks in docs/DSL.md, found {matches.Count}.");

            for (var i = 0; i < matches.Count; i++)
            {
                var block = matches[i].Groups[1].Value;
                var name = $"DSL.md#example-{i + 1}.kiosk";
                var parsed = KioskScriptParser.Parse(block, name);
                var result = await KioskScriptRunner.RunAsync(parsed);
                Assert.True(result.Passed, $"{name} failed at line {result.FailedLine}: {result.ErrorMessage}");
            }
        }

        private static string? FindDocsDslPath()
        {
            var candidates = new List<string>
            {
                Path.Combine(Directory.GetCurrentDirectory(), "docs", "DSL.md"),
                Path.Combine(AppContext.BaseDirectory, "docs", "DSL.md")
            };

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 6 && dir != null; i++)
            {
                candidates.Add(Path.Combine(dir.FullName, "docs", "DSL.md"));
                dir = dir.Parent;
            }

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }
    }
}
