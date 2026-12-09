namespace Pulse;

/// <summary>How safe an item is to remove, shown as a coloured label.</summary>
public enum DebloatLevel
{
    /// <summary>Does nothing useful for almost everyone.</summary>
    Junk,
    /// <summary>Useful to some people: remove it if you don't use it.</summary>
    Optional,
    /// <summary>Shown so people know what it is, but better left alone.</summary>
    Keep,
}

public enum DebloatKind { App, Setting, Service, Task, Storage, Action }

/// <summary>One thing the Debloat page can remove or turn off, with plain-English info and an undo.</summary>
public sealed class DebloatItem : Notifier
{
    public string Id { get; init; } = "";
    public string Category { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>What it is / does.</summary>
    public string What { get; init; } = "";
    /// <summary>Should you remove it, and what changes if you do.</summary>
    public string Advice { get; init; } = "";
    public DebloatLevel Level { get; init; }
    public DebloatKind Kind { get; init; }
    public bool NeedsAdmin { get; init; }
    /// <summary>Part of the one-click "clean up recommended" set.</summary>
    public bool Recommended { get; set; }
    /// <summary>False if Pulse won't touch it (shown for information only).</summary>
    public bool CanChange { get; init; } = true;

    /// <summary>Installed / exists on this PC. Items that aren't present are hidden.</summary>
    public bool Present { get; set; } = true;
    /// <summary>Bytes of disk it uses, when known.</summary>
    public long Size { get; set; }

    bool _clean;
    /// <summary>Already removed / turned off.</summary>
    public bool Clean { get => _clean; set { _clean = value; N(nameof(Clean)); } }

    // ---- platform data (Windows)
    public string[] Packages { get; init; } = Array.Empty<string>();
    public RegValue[] Values { get; init; } = Array.Empty<RegValue>();
    public string[] Services { get; init; } = Array.Empty<string>();
    /// <summary>Start type to put back on undo: auto, delayed-auto or demand.</summary>
    public string ServiceDefault { get; init; } = "demand";
    public string[] Tasks { get; init; } = Array.Empty<string>();
}

/// <summary>A registry value: <see cref="On"/> is the debloated value, <see cref="Off"/> what undo puts back (null = delete it).</summary>
public sealed record RegValue(string Hive, string Path, string Name, int On, int? Off, bool AdminOnly = false);
