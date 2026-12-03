namespace Atheriz.Hooks;

// Used with CLR types at installation and Roslyn symbols when compiling scripts.
internal sealed class HookSignature<T>(T[] arguments, T result, bool hasResult)
{
    public bool HasResult => hasResult;

    public override string ToString() => $"({string.Join(", ", arguments.Select(type => type?.ToString()))}) => {result}";

    public static bool Accepts(IEnumerable<HookSignature<T>> shapes, T[] parameters, int required,
        T handlerResult, bool returnsVoid, bool before, bool after, bool replace, Func<T, T, bool> canPass)
    {
        bool matched = false;
        foreach (var shape in shapes)
        {
            bool acceptsArguments = Fits(shape.Arguments.Length);
            bool acceptsResult = after && shape.HasResult && Fits(shape.Arguments.Length + 1);
            if (!acceptsArguments && !acceptsResult) continue;
            for (int i = 0; i < shape.Arguments.Length; i++)
                if (!canPass(shape.Arguments[i], parameters[i])) return false;
            if (acceptsResult && !canPass(shape.Result, parameters[shape.Arguments.Length])) return false;
            if (replace && acceptsArguments && returnsVoid == shape.HasResult) return false;
            if ((after || replace) && !returnsVoid && (!shape.HasResult || !canPass(handlerResult, shape.Result)))
                return false;
            matched |= acceptsResult || acceptsArguments && (before || after || replace);
        }
        return matched;

        bool Fits(int count) => required <= count && count <= parameters.Length;
    }

    private T[] Arguments => arguments;
    private T Result => result;
}
