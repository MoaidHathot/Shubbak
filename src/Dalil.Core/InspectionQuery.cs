using Shubbak.Ipc;

namespace Dalil.Core;

/// <summary>Only these read-only operations can be issued by an inspection row.</summary>
public enum InspectionKind : byte { None, Shortcut, Rule }

public readonly record struct InspectionQuery(InspectionKind Kind, string Text)
{
    public string Method => Kind switch
    {
        InspectionKind.Shortcut => InspectionReport.ShortcutMethod,
        InspectionKind.Rule => InspectionReport.RuleMethod,
        _ => throw new InvalidOperationException("Not an inspection row."),
    };
}
