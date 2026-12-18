using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FTX1Control.Services;

var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-FpgaLogChecks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    var path = Path.Combine(directory, "FPGA_LCD.log");
    var log = new FpgaLcdLog(path, summaryInterval: TimeSpan.FromMilliseconds(50));
    log.Record("ERROR", "read", "timeout");
    var deadline = DateTime.UtcNow.AddSeconds(5);
    while (!File.Exists(path) && DateTime.UtcNow < deadline)
        await Task.Delay(10);
    Check(File.Exists(path), "The first event was not written promptly.");
    log.Record("ERROR", "read", "timeout");
    log.Record("ERROR", "read", "timeout");
    deadline = DateTime.UtcNow.AddSeconds(5);
    while (!File.ReadAllText(path).Contains("Powtórzenia od poprzedniego wpisu: 2")
        && DateTime.UtcNow < deadline)
        await Task.Delay(50);
    await log.CompleteAsync();
    var content = File.ReadAllText(path);
    Check(content.Contains("[ERROR] read | timeout"), "Event format is missing.");
    Check(content.Contains("Powtórzenia od poprzedniego wpisu: 2"), "Repetitions were not summarized.");
    Check(content.Split("timeout").Length - 1 == 2, "Repeated events were written individually.");

    var resumed = new FpgaLcdLog(path);
    resumed.Record("INFO", "connected", "port=COM1");
    await resumed.CompleteAsync();
    Check(File.ReadAllText(path).Contains("timeout") && File.ReadAllText(path).Contains("connected"),
        "The log was not preserved across instances.");

    var rotatePath = Path.Combine(directory, "rotate.log");
    var rotating = new FpgaLcdLog(rotatePath, maxBytes: 300);
    for (var index = 0; index < 30; index++)
        rotating.Record("WARNING", "test", $"event={index}; " + new string('x', 55));
    await rotating.CompleteAsync();
    Check(Enumerable.Range(1, 3).All(index => File.Exists(rotatePath + "." + index)),
        "Three rotated files were not retained.");
    Check(!File.Exists(rotatePath + ".4"), "Too many rotated files were retained.");
    Check(Enumerable.Range(0, 4).All(index =>
        new FileInfo(index == 0 ? rotatePath : rotatePath + "." + index).Length <= 300),
        "A rotated log exceeded the size limit.");

    var failing = new FpgaLcdLog(directory);
    failing.Record("ERROR", "test", "inaccessible path");
    await failing.CompleteAsync();
    Console.WriteLine("FPGA LCD log checks passed.");
}
finally
{
    Directory.Delete(directory, recursive: true);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
