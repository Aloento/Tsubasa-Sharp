namespace TsubasaSharp.Protocol;

/// <summary>One NACK request: generation, symbols already held, and retry marker.</summary>
public readonly record struct NackEntry(uint Gen, ushort Have, byte Try);
