using System;
using Game;

namespace Cargo3.Briar;

internal static class GameCompatibility
{
    internal const string TargetVersion = "1.7.0f1";
    internal static readonly Guid VerifiedModule = new("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d");
    internal static Guid RuntimeModule { get; } = typeof(GameSystemBase).Module.ModuleVersionId;
    internal static bool Verified => RuntimeModule == VerifiedModule;

    internal static string Describe() =>
        $"target={TargetVersion} runtime_mvid={RuntimeModule:D} status={(Verified ? "verified" : "unsupported")}";
}
