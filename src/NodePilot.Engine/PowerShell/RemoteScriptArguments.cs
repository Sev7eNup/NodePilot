using System.Management.Automation.Language;
using NodePilot.Core.Activities;
using NodePilot.Core.Interfaces;

namespace NodePilot.Engine.PowerShell;

/// <summary>Values bound by WinRM to the generated script's private array parameter.</summary>
internal sealed class RemoteScriptArguments
{
    private readonly List<string> _values = [];
    private readonly HashSet<string> _aliases;
    private readonly bool _usesDynamicInputs;

    public RemoteScriptArguments(string userScript, IEnumerable<string>? declaredInputs = null)
    {
        _aliases = new HashSet<string>(declaredInputs ?? [], StringComparer.OrdinalIgnoreCase);
        _usesDynamicInputs = CollectReferencedAliases(userScript, _aliases);
    }

    public bool UsesAlias(string name, bool global) => _aliases.Contains(name) || (!global && _usesDynamicInputs);

    public int Count => _values.Count;

    public string Bind(string value)
    {
        var index = _values.Count;
        _values.Add(value);
        return $"$__npRemoteValues[{index}]";
    }

    public string StringExpression(string value, bool nested)
    {
        var lookup = Bind(value);
        return nested ? $"({lookup})" : $"\"$({lookup})\"";
    }

    public Task<RemoteExecutionResult> ExecuteAsync(IRemoteSession session, string script, int? timeout, CancellationToken ct)
        => _values.Count == 0
            ? session.ExecuteScriptAsync(script, timeout, ct)
            : session.ExecuteScriptAsync(script, _values.ToArray(), timeout, ct);

    private static bool CollectReferencedAliases(string script, HashSet<string> names)
    {
        var dynamicInputs = false;
        var ast = Parser.ParseInput(script, out _, out _);
        // Straight-line assignments shadow an upstream alias after their right-hand side runs.
        var initializedAt = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (ast.EndBlock is { } block)
        {
            foreach (var assignment in block.Statements.OfType<AssignmentStatementAst>())
                if (assignment.Operator == TokenKind.Equals && assignment.Left is VariableExpressionAst assigned && assigned.VariablePath.IsUnqualified)
                    initializedAt.TryAdd(assigned.VariablePath.UserPath, assignment.Extent.EndOffset);
        }
        foreach (var node in ast.FindAll(n => n is VariableExpressionAst or IndexExpressionAst or MemberExpressionAst or CommandAst, true))
        {
            switch (node)
            {
                case VariableExpressionAst variable when variable.VariablePath.IsUnqualified:
                    if (IsParams(variable))
                    {
                        if (variable.Parent is not (IndexExpressionAst or MemberExpressionAst)) dynamicInputs = true;
                    }
                    else if (!PowerShellReservedVariables.IsReserved(variable.VariablePath.UserPath)
                        && !(variable.Parent is AssignmentStatementAst assignment && assignment.Left == variable && assignment.Operator == TokenKind.Equals)
                        && (!initializedAt.TryGetValue(variable.VariablePath.UserPath, out var end) || variable.Extent.StartOffset < end
                            || EnclosingScriptBlock(variable) != ast))
                        names.Add(variable.VariablePath.UserPath);
                    break;
                case IndexExpressionAst index when IsParams(index.Target) && index.Index is StringConstantExpressionAst key:
                    names.Add(key.Value);
                    break;
                case IndexExpressionAst index when IsParams(index.Target):
                    dynamicInputs = true;
                    break;
                case InvokeMemberExpressionAst method when IsParams(method.Expression):
                    dynamicInputs = true;
                    if (method.Member is StringConstantExpressionAst methodName && method.Arguments is [StringConstantExpressionAst item]
                        && methodName.Value.Equals("get_Item", StringComparison.OrdinalIgnoreCase)) names.Add(item.Value);
                    break;
                case MemberExpressionAst member when IsParams(member.Expression) && member.Member is StringConstantExpressionAst key:
                    dynamicInputs |= key.Value.Equals("Keys", StringComparison.OrdinalIgnoreCase) || key.Value.Equals("Values", StringComparison.OrdinalIgnoreCase);
                    names.Add(key.Value);
                    break;
                case CommandAst command when string.Equals(command.GetCommandName(), "Get-Variable", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(command.GetCommandName(), "gv", StringComparison.OrdinalIgnoreCase):
                    dynamicInputs = true;
                    AddVariableCommandNames(command, names);
                    break;
            }
        }
        return dynamicInputs;
    }

    private static void AddVariableCommandNames(CommandAst command, HashSet<string> names)
    {
        // -Name may also be positional. Scope and other parameter values are not variable names.
        for (var i = 1; i < command.CommandElements.Count; i++)
        {
            CommandElementAst? element = command.CommandElements[i];
            if (element is CommandParameterAst parameter)
            {
                if (parameter.ParameterName.Equals("ValueOnly", StringComparison.OrdinalIgnoreCase)) continue;
                element = parameter.Argument ?? (i + 1 < command.CommandElements.Count ? command.CommandElements[++i] : null);
                if (!parameter.ParameterName.Equals("Name", StringComparison.OrdinalIgnoreCase)) continue;
            }
            if (element is StringConstantExpressionAst literal && !PowerShellReservedVariables.IsReserved(literal.Value))
                names.Add(literal.Value);
            if (element is ArrayLiteralAst array)
                foreach (var key in array.Elements.OfType<StringConstantExpressionAst>())
                    if (!PowerShellReservedVariables.IsReserved(key.Value)) names.Add(key.Value);
        }
    }

    private static ScriptBlockAst? EnclosingScriptBlock(Ast node)
    {
        for (Ast? parent = node.Parent; parent is not null; parent = parent.Parent)
            if (parent is ScriptBlockAst block) return block;
        return null;
    }

    private static bool IsParams(Ast target) => target is VariableExpressionAst variable
        && variable.VariablePath.UserPath.Equals("Params", StringComparison.OrdinalIgnoreCase);
}
