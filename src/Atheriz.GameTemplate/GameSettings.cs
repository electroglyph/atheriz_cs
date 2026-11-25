namespace MyGame;


/// <summary>
/// Game settings — mirrors generated <c>settings.py</c>.
/// Override defaults from <see cref="AtherizSettings"/> here.
/// This template intentionally does NOT mutate engine via reflection at startup;
/// register entity replacements via <c>[EntityReplacement]</c>; the generated host registers them at startup.
/// </summary>
/// <remarks>
/// Template source for <c>atheriz new</c> — scaffolded into new game folders by
/// <c>GameTemplateGenerator</c> as the generated game's settings file.
/// Only values that differ from the engine defaults live here.
/// </remarks>
public static class GameSettings
{
    // Only overrides live here: SavePath/SecretPath match the engine
    // defaults ("save"/"secret"), so they are inherited, not re-declared.

    // Display — mirrors SERVERNAME="AtheriZ"
    public const string ServerName = "MyGame";

    // Mirrors copy_web_folder — webclient now included, so keep sync check on.
    public const bool WebclientSyncCheck = true;

    // CLASS_INJECTIONS equivalent — C# uses [EntityReplacement] attributes.
    // Python: ("local_module","ClassName","target_import_path") tuple list at new.py:312-323
    // C#: decorate your custom type:
    //   [EntityReplacement(typeof(Atheriz.Core.Objects.GameObject), typeof(CustomObject))]
    //   [EntityReplacement(typeof(Atheriz.Core.Objects.Account), typeof(CustomAccount))]
    //   [EntityReplacement(typeof(Atheriz.Core.Objects.Channel), typeof(CustomChannel))]
    //   [EntityReplacement(typeof(Atheriz.Core.Objects.Node), typeof(CustomNode))]
    //   [EntityReplacement(typeof(Atheriz.Core.Objects.Script), typeof(CustomScript))]
    // Atheriz.PluginGen turns class and assembly declarations into typed host registrations.
    // Rebuild the game host and restart the server to pick up game-code changes.

    // Example: point to AtherizSettings for overrides
    // See Atheriz.Core.Settings.AtherizSettings for full list (mirrors atheriz/settings.py:317).
}
