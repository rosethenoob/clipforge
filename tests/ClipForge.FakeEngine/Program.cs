using System.Text.Json.Nodes;

// Stands in for clipforge-engine.exe in tests: it speaks the same line protocol but captures nothing, so a test can
// make it refuse a command, crash, or report something the real engine only does when a drive is full.
//
// Started like the real one: --data-dir <folder>. In that folder:
//   commands.log   every command received, one name per line
//   last-<cmd>.json   the newest message of each command
//   last-save-id.txt   the id of the newest save, which an answer to it has to name
//   behavior.txt   read again for every command, one rule per line: "fail <cmd>", "crash <cmd>", "fail-once <cmd>",
//                  "crash-once <cmd>" or "no-picture <cmd>" (is slow, then reports an empty picture before answering)
// Commands of its own: "emit" sends its "message" back as an event; "freeze" answers, then goes quiet for good
// without exiting, like an engine stuck in a driver.
// Like the real one it reports something all the time, so silence means it's stuck.
//
// Started any other way, for example in place of ffmpeg, it hangs.
if (args is not ["--data-dir", var folder])
{
    Thread.Sleep(Timeout.Infinite);
    return 1;
}
var isFrozen = false;
var log = Path.Combine(folder, "commands.log");
var behavior = Path.Combine(folder, "behavior.txt");

Send(new JsonObject { ["event"] = "engineReady" });
new Thread(() =>
{
    while (!Volatile.Read(ref isFrozen))
    {
        Send(new JsonObject { ["event"] = "audioLevels" });
        Thread.Sleep(20);
    }
}) { IsBackground = true }.Start();
while (Console.In.ReadLine() is { } line)
{
    var message = JsonNode.Parse(line)!;
    var command = message["cmd"]!.GetValue<string>();
    using (var file = new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) // a test may be reading it
        file.Write(System.Text.Encoding.UTF8.GetBytes(command + "\n"));
    File.WriteAllText(Path.Combine(folder, $"last-{command}.json"), line);
    if (message["saveId"]?.GetValue<string>() is { } saveId)
        File.WriteAllText(Path.Combine(folder, "last-save-id.txt"), saveId);
    var rules = File.Exists(behavior) ? File.ReadAllLines(behavior) : [];
    if (rules.Contains("crash " + command) || IsFirst("crash-once " + command))
        Environment.Exit(3);

    var fails = rules.Contains("fail " + command) || IsFirst("fail-once " + command);
    if (rules.Contains("no-picture " + command))
    {
        Thread.Sleep(300);
        Send(new JsonObject { ["event"] = "stats", ["replayActive"] = true });
    }

    // Whether this rule is set and hasn't been used yet. Remembered in a file, because a crash ends this process.
    bool IsFirst(string rule)
    {
        var used = Path.Combine(folder, "used " + rule);
        if (!rules.Contains(rule) || File.Exists(used))
            return false;
        File.WriteAllText(used, "");
        return true;
    }
    if (!fails && command is "startReplay" or "stopReplay")
        Send(new JsonObject { ["event"] = "replayState", ["active"] = command == "startReplay", ["code"] = 0 });
    if (command == "emit")
        Send((JsonObject)message["message"]!.DeepClone());
    var reply = new JsonObject { ["event"] = "reply", ["requestId"] = message["requestId"]!.DeepClone(), ["ok"] = !fails };
    if (fails)
        reply["error"] = "Refused by the fake engine.";
    Send(reply);
    if (command == "freeze")
    {
        Volatile.Write(ref isFrozen, true);
        Thread.Sleep(Timeout.Infinite);
    }
    if (command == "shutdown")
        break;
}
return 0;

static void Send(JsonObject message)
{
    lock (Console.Out)
    {
        Console.Out.WriteLine(message.ToJsonString());
        Console.Out.Flush();
    }
}
