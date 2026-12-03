using MapGrid = System.Collections.Generic.Dictionary<(int X, int Y), string>;
using LegendEntries = System.Collections.Generic.List<(string Symbol, string Description, (int X, int Y) Coordinate)>;

namespace Atheriz.Core.Objects;

// Canonical hook names dispatched by GameObject.Hookable. Script methods
// with a matching name (marked Before/After/Replace) attach as hooks, so
// dispatch sites reference these constants instead of string literals —
// a typo becomes a compile error instead of a silently skipped hook.
// Values are the exact runtime hook names; renaming a value re-keys hooks.
// Each constant also carries its delegate signatures ([HookArgs]):
// the single source Atheriz.HookGen compiles into the HookName enum map.
public static class HookNames
{
    [HookArgs(typeof(Action<Globals.GameTime.GameTimeInfo, Dictionary<string, System.Text.Json.JsonElement>>))] public const string AtAlarm = "at_alarm";
    [HookArgs(typeof(Action))] public const string AtCreate = "at_create";
    [HookArgs(typeof(Func<GameObject, bool>))] public const string AtDelete = "at_delete";
    [HookArgs(typeof(Action<GameObject>))] public const string AtDesc = "at_desc";
    [HookArgs(typeof(Action))] public const string AtDisconnect = "at_disconnect";
    [HookArgs(typeof(Action<GameObject>))] public const string AtDrop = "at_drop";
    [HookArgs(typeof(Action<string, string, double, bool>))] public const string AtEmitSound = "at_emit_sound";
    [HookArgs(typeof(Action<GameObject>))] public const string AtGet = "at_get";
    [HookArgs(typeof(Action<GameObject, GameObject>))] public const string AtGive = "at_give";
    [HookArgs(typeof(Func<GameObject, string, string, double, bool, double>))] public const string AtHear = "at_hear";
    [HookArgs(typeof(Action))] public const string AtInit = "at_init";
    [HookArgs(typeof(Action))] public const string AtInstall = "at_install";
    [HookArgs(typeof(Action<LegendEntries, bool, string>))] public const string AtLegendUpdate = "at_legend_update";
    [HookArgs(typeof(Func<GameObject, string>))] public const string AtLook = "at_look";
    [HookArgs(typeof(Action<string>))] public const string AtLunarEvent = "at_lunar_event";
    [HookArgs(typeof(Action<string, LegendEntries, int, int, bool, string>))] public const string AtMapUpdate = "at_map_update";
    [HookArgs(typeof(Func<string, GameObject, string, bool>))] public const string AtMsgReceive = "at_msg_receive";
    [HookArgs(typeof(Action<string, GameObject, string>))] public const string AtMsgSend = "at_msg_send";
    [HookArgs(typeof(Action<GameObject, string>))] public const string AtObjectLeave = "at_object_leave";
    [HookArgs(typeof(Action<GameObject, string>))] public const string AtObjectReceive = "at_object_receive";
    [HookArgs(typeof(Action<MoveDetails>))] public const string AtPostMove = "at_post_move";
    [HookArgs(typeof(Action))] public const string AtPostPuppet = "at_post_puppet";
    [HookArgs(typeof(Func<GameObject, bool>))] public const string AtPreDrop = "at_pre_drop";
    [HookArgs(typeof(Func<GameObject, string, string, double, bool, (bool, GameObject, string, string, double, bool)>))] public const string AtPreEmitSound = "at_pre_emit_sound";
    [HookArgs(typeof(Func<GameObject, bool>))] public const string AtPreGet = "at_pre_get";
    [HookArgs(typeof(Func<GameObject, GameObject, bool>))] public const string AtPreGive = "at_pre_give";
    [HookArgs(typeof(Func<GameObject, string, string, double, bool, (bool, GameObject, string, string, double, bool)>))] public const string AtPreHear = "at_pre_hear";
    [HookArgs(typeof(Func<MapGrid, MapGrid>))] public const string AtPreMapRender = "at_pre_map_render";
    [HookArgs(typeof(Func<GameObject, string, bool>))] public const string AtPreMove = "at_pre_move";
    [HookArgs(typeof(Func<GameObject, string, bool>))] public const string AtPreObjectLeave = "at_pre_object_leave";
    [HookArgs(typeof(Func<GameObject, string, bool>))] public const string AtPreObjectReceive = "at_pre_object_receive";
    [HookArgs(typeof(Func<GameObject, GameObject, bool>))] public const string AtPrePut = "at_pre_put";
    [HookArgs(typeof(Func<GameObject, bool>))] public const string AtPrePuppet = "at_pre_puppet";
    [HookArgs(typeof(Func<string, string>))] public const string AtPreSay = "at_pre_say";
    [HookArgs(typeof(Action<GameObject>))] public const string AtPuppet = "at_puppet";
    [HookArgs(typeof(Action<GameObject, GameObject>))] public const string AtPut = "at_put";
    [HookArgs(typeof(Action<string, bool>), typeof(Action<string, object, string, IEnumerable<GameObject>, string, string, bool, IDictionary<string, object>>))] public const string AtSay = "at_say";
    [HookArgs(typeof(Action<string>))] public const string AtSolarEvent = "at_solar_event";
    [HookArgs(typeof(Action))] public const string AtTick = "at_tick";
    [HookArgs(typeof(Action<GameObject>))] public const string AtUnpuppet = "at_unpuppet";
    [HookArgs(typeof(Func<GameObject, string>))] public const string ReturnAppearance = "return_appearance";
    [HookArgs(typeof(Action), typeof(Action<object>))] public const string AtServerStart = "at_server_start";
    [HookArgs(typeof(Action), typeof(Action<object>))] public const string AtServerStop = "at_server_stop";
    [HookArgs(typeof(Action), typeof(Action<object>))] public const string AtServerReload = "at_server_reload";
}
