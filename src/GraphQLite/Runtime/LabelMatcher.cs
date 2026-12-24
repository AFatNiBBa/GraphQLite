using GraphQLite.Cypher;
using GraphQLite.Storage;

namespace GraphQLite.Runtime;

/// <summary>A <see cref="LabelExpression"/> (AND / OR / NOT of labels, dynamic labels, % wildcard) compiled to test nodes of the store.</summary>
internal abstract class LabelMatcher
{
    public abstract bool Matches(ExecContext ctx, long node);

    public static LabelMatcher Compile(LabelExpression e, Func<LabelDynamic, DynamicTokens> dynamic) => e switch
    {
        LabelName n => new Name(new TokenRef(n.Name, TokenKind.Label)),
        LabelDynamic d => new Dynamic(dynamic(d)),
        LabelWildcard => new Wildcard(),
        LabelNot n => new Not(Compile(n.Inner, dynamic)),
        LabelAnd a => new And(Compile(a.Left, dynamic), Compile(a.Right, dynamic)),
        LabelOr o => new Or(Compile(o.Left, dynamic), Compile(o.Right, dynamic)),
        _ => throw new CypherSemanticException($"Unsupported label expression {e}"),
    };

    private sealed class Name(TokenRef token) : LabelMatcher
    {
        private readonly TokenRef _token = token;

        public override bool Matches(ExecContext ctx, long node)
        {
            int id = _token.Resolve(ctx.Store);
            return id >= 0 && ctx.Store.HasLabel(node, id);
        }
    }

    private sealed class Dynamic(DynamicTokens tokens) : LabelMatcher
    {
        private readonly DynamicTokens _tokens = tokens;
        public override bool Matches(ExecContext ctx, long node) => _tokens.Matches(ctx, node);
    }

    private sealed class Wildcard : LabelMatcher
    {
        public override bool Matches(ExecContext ctx, long node) => ctx.Store.NodeLabels(node).Length > 0;
    }

    private sealed class Not(LabelMatcher inner) : LabelMatcher
    {
        private readonly LabelMatcher _inner = inner;
        public override bool Matches(ExecContext ctx, long node) => !_inner.Matches(ctx, node);
    }

    private sealed class And(LabelMatcher left, LabelMatcher right) : LabelMatcher
    {
        private readonly LabelMatcher _left = left, _right = right;
        public override bool Matches(ExecContext ctx, long node) => _left.Matches(ctx, node) && _right.Matches(ctx, node);
    }

    private sealed class Or(LabelMatcher left, LabelMatcher right) : LabelMatcher
    {
        private readonly LabelMatcher _left = left, _right = right;
        public override bool Matches(ExecContext ctx, long node) => _left.Matches(ctx, node) || _right.Matches(ctx, node);
    }
}
