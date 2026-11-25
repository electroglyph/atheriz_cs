namespace Atheriz.Core.Objects;

/// <summary>
/// Scripts attach to GameObjects and install explicitly generated before/after/replace hooks.
/// </summary>
public class Script : GameObject
{
    private GameObject? _child;

    public Script()
    {
        IsScript = true;
    }
    // Load-path construction: no id draw (the factory adopts the stored id
    // via the base core before publication, so the generator watermark is
    // untouched by loads).
    private Script(int id) : base(id)
    {
        IsScript = true;
    }
    internal static new Script CreateForLoad(int id) => new Script(id);

    public GameObject? Child
    {
        // Locked read: every write takes SyncRoot, so a bare field read can
        // observe a half-published re-attach and detach hooks from the wrong
        // (previous) child.
        get { using (ReadScope()) return _child; }
    }

    /// <inheritdoc/>
    public override bool IsKnownProperty(string name) => name switch
    {
        "Child" or "child" or "_child" => true,
        _ => base.IsKnownProperty(name),
    };

    /// <inheritdoc/>
    public override bool TrySetProperty(string name, object? value, out string? error)
    {
        error = null;
        switch (name)
        {
            case "Child" or "child" or "_child":
                error = $"'{name}' is a read-only attribute.";
                return false;
            default:
                return base.TrySetProperty(name, value, out error);
        }
    }

    public override IEnumerable<(string name, object? value, bool isProperty)> GetExamMembers()
    {
        foreach (var m in base.GetExamMembers()) yield return m;
        object? Safe(Func<object?> f) { try { return f(); } catch { return "<error>"; } }
        yield return ("Child", Safe(() => (object?)Child), true);
    }

    /// <summary>
    /// Called when the script is installed on an object.
    /// </summary>
    public virtual void AtInstall()
    {
        Hookable(HookName.AtInstall, () => 0);
    }

    /// <summary>
    /// Generated script overrides return explicitly typed hook bindings for marked
    /// <c>at_*</c> methods and PascalCase engine hooks.
    /// </summary>
    protected virtual IReadOnlyList<HookBinding> GetHookBindings() => [];

    /// <summary>
    /// Installs the generated hook bindings onto the child object.
    /// Mirrors <c>Script.install_hooks</c> base_script.py:180-209.
    /// </summary>
    public void InstallHooks(GameObject child)
    {
        using (WriteScope())
        {
            if (_child is not null && !ReferenceEquals(_child, child))
                throw new InvalidOperationException($"Script {Id} already attached to {_child} cannot be attached to {child}");
            _child = child;
        }

        foreach (var binding in GetHookBindings())
        {
            if (binding.Hook is null)
            {
                AtherizLogger.LogError($"Script {Id}: cannot bind hook {binding.DisplayName} ({binding.FailureMessage}); hook skipped.");
                continue;
            }
            // Parse to the typed name when this is a known engine hook so the
            // attach-time arg-count check applies; custom names ride the
            // string overload unvalidated.
            if (HookNameExtensions.TryParseName(binding.Name) is { } hookName)
                child.InstallHook(hookName, binding);
            else
                child.InstallHook(binding.Name, binding);
        }

        // Here we ensure child's Scripts set includes this script's Id (mirrors Python child.scripts.add(script.id))
        // Only mark modified if actually added (so resolve_relations after load does not dirty)
        child.AddScriptId(this.Id);

        AtInstall();
    }

    /// <summary>
    /// Removes this script's hooks and script id from the child object.
    /// </summary>
    public void RemoveHooks(GameObject? child = null)
    {
        if (child is null)
        {
            using (ReadScope()) child = _child;
        }
        if (child is null) return;
        var bindings = GetHookBindings();
        using (child.WriteScope())
        {
            // Fetch inside the lock: the live dict must not be grabbed
            // beforehand (a concurrent InstallHook could replace it).
            var hooksDict = child.HooksRawNoLock;
            foreach (var binding in bindings)
            {
                if (hooksDict.TryGetValue(binding.Name, out var list))
                {
                    // Remove by target identity: GameObject equality uses
                    // ids, and a replacement instance may share an id.
                    for (int i = list.Count - 1; i >= 0; i--)
                        if (list[i].Hook?.Target is { } target && ReferenceEquals(target, this))
                            list.RemoveAt(i);
                }
            }
        }

        // Also remove from child's scripts set
        child.RemoveScriptId(this.Id);

        using (WriteScope())
        {
            if (ReferenceEquals(_child, child)) _child = null;
        }
    }
}
