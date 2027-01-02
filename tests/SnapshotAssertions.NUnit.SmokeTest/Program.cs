using System;
using NUnitLite;
using Smoke.Consumer;

var failed = new AutoRun(typeof(SmokeTests).Assembly).Execute(args);

// NUnitLite also gives 0 when it finds no test.
if (failed == 0 && SmokeTests.Finished == 0)
{
    Console.Error.WriteLine("No test ran.");
    return 1;
}

return failed;
