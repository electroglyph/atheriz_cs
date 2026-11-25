// Project-wide usings: these namespaces were imported in 20+ files each
// (measured 2026-09-09: Objects 68, Globals 61, Settings 38, Utils 26,
// Commands 23, System.Text.Json 20). Per-file `using` lines for them are
// removed; the build (TreatWarningsAsErrors + EnforceCodeStyleInBuild,
// IDE0005) enforces that no redundant line comes back.
global using Atheriz.Core.Commands;
global using Atheriz.Core.Globals;
global using Atheriz.Core.Objects;
global using Atheriz.Core.Settings;
global using Atheriz.Core.Utils;
global using System.Text.Json;
global using TargetParameterCountException = System.Reflection.TargetParameterCountException;
