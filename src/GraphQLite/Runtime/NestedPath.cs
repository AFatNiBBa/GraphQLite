using System.Text;
using GraphQLite.Storage;

namespace GraphQLite.Runtime;

/// <summary>One step of <c>x.a['b'][0]</c>: a key, or a constant position of a list.</summary>
/// <param name="brackets">Written as <c>['b']</c>: on some types it fails in another way than <c>.b</c>.</param>
internal sealed class PathStep(string? key, long position, bool brackets)
{
    public readonly string? Key = key;
    public readonly long Position = position;
    /// <summary>The key as it is stored inside a map.</summary>
    public readonly byte[] Utf8 = key is null ? [] : Encoding.UTF8.GetBytes(key);
    /// <summary>The key as property of an entity.</summary>
    public readonly TokenRef Token = new(key ?? "", TokenKind.PropKey);

    public Value Apply(ExecContext ctx, in Value target) =>
        Key is null ? ExprOps.Index(ctx, target, Value.FromInt(Position))
        : brackets ? ExprOps.Index(ctx, target, Value.FromString(Key))
        : ExprOps.Property(ctx, target, Token);
}

/// <summary>
/// Evaluates a chain of steps. What is inside a property of an entity is found in its stored bytes: the maps and the
/// lists on the way are never built.
/// </summary>
internal sealed class NestedPath(PathStep[] steps)
{
    public Value Eval(ExecContext ctx, Value v)
    {
        for (int i = 0; i < steps.Length; i++)
        {
            if (v.Kind is ValueKind.Node or ValueKind.Relationship && i + 1 < steps.Length && steps[i].Key != null)
                v = ctx.Store.NestedProp(v, steps[i].Token.Resolve(ctx.Store), steps, ref i);
            else
                v = steps[i].Apply(ctx, v);
        }
        return v;
    }
}
