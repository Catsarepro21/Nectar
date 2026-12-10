// SPDX-License-Identifier: GPL-2.0-only
using NekoDrop;

int passed = 0;

void Assert(bool condition, string message)
{
    if (!condition)
    {
        Console.Error.WriteLine($"FAIL: {message}");
        Environment.Exit(1);
    }
    passed++;
}

// 1. Valid PID and parent start ticks are accepted.
Assert(
    App.TryParseNectarParentArgs(
        new[] { "--nectar-bridge", "--nectar-managed-parent", "4242", "--nectar-managed-parent-start", "133800000000000000" },
        out int pid,
        out long startTicks)
    && pid == 4242
    && startTicks == 133800000000000000L,
    "Valid --nectar-managed-parent and --nectar-managed-parent-start args should parse"
);

// 2. Missing --nectar-managed-parent-start flag is rejected.
Assert(
    !App.TryParseNectarParentArgs(
        new[] { "--nectar-bridge", "--nectar-managed-parent", "4242" },
        out _,
        out _),
    "Missing --nectar-managed-parent-start must be rejected"
);

// 3. Missing value after --nectar-managed-parent-start is rejected.
Assert(
    !App.TryParseNectarParentArgs(
        new[] { "--nectar-managed-parent", "4242", "--nectar-managed-parent-start" },
        out _,
        out _),
    "Missing value after --nectar-managed-parent-start must be rejected"
);

// 4. Non-numeric or non-positive start ticks are rejected.
Assert(
    !App.TryParseNectarParentArgs(
        new[] { "--nectar-managed-parent", "4242", "--nectar-managed-parent-start", "not-a-number" },
        out _,
        out _),
    "Non-numeric start ticks must be rejected"
);
Assert(
    !App.TryParseNectarParentArgs(
        new[] { "--nectar-managed-parent", "4242", "--nectar-managed-parent-start", "0" },
        out _,
        out _),
    "Zero start ticks must be rejected"
);
Assert(
    !App.TryParseNectarParentArgs(
        new[] { "--nectar-managed-parent", "4242", "--nectar-managed-parent-start", "-100" },
        out _,
        out _),
    "Negative start ticks must be rejected"
);

// 5. Missing or invalid PID is rejected.
Assert(
    !App.TryParseNectarParentArgs(
        new[] { "--nectar-managed-parent", "0", "--nectar-managed-parent-start", "133800000000000000" },
        out _,
        out _),
    "Non-positive PID must be rejected"
);

// 6. Start-time matching accepts exact match and rejects mismatched ticks.
Assert(
    App.IsMatchingParentStartTime(133800000000000000L, 133800000000000000L),
    "Exact matching parent start ticks should succeed"
);
Assert(
    !App.IsMatchingParentStartTime(133800000000000001L, 133800000000000000L),
    "Mismatched parent start ticks must be rejected"
);
Assert(
    !App.IsMatchingParentStartTime(0L, 0L),
    "Zero expected start ticks must be rejected"
);

var handoff = Path.GetTempFileName();
try
{
    Assert(App.NectarHandoffPath(handoff) == Path.GetFullPath(handoff), "Existing regular file is accepted");
    Assert(App.NectarHandoffPath(Path.GetDirectoryName(handoff)!) is null, "A directory cannot be sent by file handoff");
    Assert(App.NectarHandoffPath("relative-file.txt") is null, "Relative paths are rejected");
}
finally { File.Delete(handoff); }
Assert(App.NectarHandoffPath(handoff) is null, "A missing file is reported without throwing");

Console.WriteLine($"PASS: All {passed} NectarBridge assertions passed.");
