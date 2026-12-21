using Shiny.UniversalHubs.AotTests;

// published by tests/aot-test.sh; exits 0 when every check passed
var failed = 0;
foreach (var transport in ScenarioChecks.Transports)
    failed += await ScenarioChecks.Run(transport);
foreach (var transport in ScenarioChecks.Transports)
    failed += await ScenarioChecks.Run(transport, paired: true);
failed += await HubChecks.Run();
failed += await MeshChecks.Run();
failed += await GameChecks.Run();

Console.WriteLine(failed == 0 ? "PASS" : $"FAIL: {failed} check(s)");
return failed == 0 ? 0 : 1;
