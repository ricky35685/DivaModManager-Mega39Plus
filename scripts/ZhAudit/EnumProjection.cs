using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ZhAudit;

internal static class EnumProjection
{
    // Inspect the invoked method, not its entire receiver chain. Enum.GetValues<T>()
    // is one source even if followed by Select, ToList, or more LINQ operators.
    public static bool IsEnumSource(InvocationExpressionSyntax call, SemanticModel model)
    {
        var method = call.Expression switch
        {
            MemberAccessExpressionSyntax access => access.Name,
            SimpleNameSyntax simple => simple,
            _ => null
        };
        if (method?.Identifier.ValueText is not ("GetValues" or "GetName" or "GetNames")) return false;
        if (model.GetSymbolInfo(call).Symbol is IMethodSymbol bound)
            return bound.ContainingType.SpecialType == SpecialType.System_Enum;
        // If binding failed, keep the obvious Enum calls in the review queue.
        return call.Expression is MemberAccessExpressionSyntax member &&
               member.Expression.ToString() is "Enum" or "System.Enum" or "global::System.Enum";
    }

    public static bool IsTranslated(InvocationExpressionSyntax source, SemanticModel model)
    {
        if (model.GetSymbolInfo(source).Symbol is not IMethodSymbol
            { Name: "GetValues", ContainingType.SpecialType: SpecialType.System_Enum }) return false;
        if (source.Parent is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Select" } select ||
            select.Parent is not InvocationExpressionSyntax projection ||
            model.GetSymbolInfo(projection).Symbol is not IMethodSymbol { ReducedFrom: { } linq } ||
            linq.ContainingType.ToDisplayString() != "System.Linq.Enumerable" ||
            projection.ArgumentList.Arguments is not [{ Expression: LambdaExpressionSyntax lambda }]) return false;

        // Only allow the real translation of this lambda's parameter. A method with
        // the same short name, dead calls, and partially translated branches fail.
        ParameterSyntax? parameter = lambda switch
        {
            SimpleLambdaExpressionSyntax simple => simple.Parameter,
            ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters: [var single] } => single,
            _ => null
        };
        var body = lambda.Body switch
        {
            ExpressionSyntax expression => expression,
            BlockSyntax { Statements: [ReturnStatementSyntax statement] } => statement.Expression,
            _ => null
        };
        if (parameter is null || Unwrap(body) is not InvocationExpressionSyntax mapping ||
            !IsDisplayMethod(mapping, model, "Label") ||
            mapping.ArgumentList.Arguments is not [var input]) return false;

        var symbol = model.GetDeclaredSymbol(parameter);
        return symbol is not null && SymbolEqualityComparer.Default.Equals(
            symbol, model.GetSymbolInfo(Unwrap(input.Expression)!).Symbol);
    }

    private static ExpressionSyntax? Unwrap(ExpressionSyntax? expression)
    {
        while (expression is ParenthesizedExpressionSyntax grouped) expression = grouped.Expression;
        return expression;
    }

    private static bool IsDisplayMethod(InvocationExpressionSyntax mapping, SemanticModel model, string name)
    {
        return model.GetSymbolInfo(mapping).Symbol is IMethodSymbol
        {
            IsStatic: true, Parameters: [{ Type.SpecialType: SpecialType.System_Enum }],
            ReturnType.SpecialType: SpecialType.System_String
        } method && method.Name == name && method.ContainingType.ToDisplayString() == "DivaModManager.ModDisplay";
    }
}
