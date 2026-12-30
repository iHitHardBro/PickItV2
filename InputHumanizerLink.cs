#nullable enable
using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Windows.Forms;
using ExileCore.Shared;
using Vector2 = System.Numerics.Vector2;

namespace PickIt;

/// <summary>
/// Typed calls into the input controller InputHumanizer hands out through PluginBridge
/// ("InputHumanizer.TryGetInputController"). The controller type lives in the InputHumanizer assembly, which this
/// plugin never references, so the methods are found by name on the runtime type of the controller and compiled
/// once into delegates. A controller of the same type reuses the bound link; a new type (InputHumanizer reloaded
/// or updated) is bound again.
/// </summary>
internal sealed class InputHumanizerLink
{
    /// <summary><c>MoveMouse(Vector2)</c>, awaitable.</summary>
    public required Func<object, Vector2, SyncTask<bool>> MoveMouse { get; init; }

    /// <summary><c>Click(MouseButtons)</c>, awaitable; the optional cancellation token of the controller takes its default.</summary>
    public required Func<object, MouseButtons, SyncTask<bool>> Click { get; init; }

    public required Type ControllerType { get; init; }

    /// <summary>Bind MoveMouse and Click on <paramref name="controllerType"/>. Null with <paramref name="broken"/>
    /// naming the first link that does not fit.</summary>
    public static InputHumanizerLink? Bind(Type controllerType, out string? broken)
    {
        broken = null;
        var name = controllerType.FullName ?? controllerType.Name;
        if (!typeof(IDisposable).IsAssignableFrom(controllerType))
        {
            broken = $"{name} is not IDisposable: the input lock could never be released";
            return null;
        }

        try
        {
            var ctl = Expression.Parameter(typeof(object), "controller");
            var pos = Expression.Parameter(typeof(Vector2), "pos");
            var button = Expression.Parameter(typeof(MouseButtons), "button");
            var moveMouse = Find(controllerType, "MoveMouse", new[] { typeof(Vector2) }, out broken);
            if (moveMouse == null) return null;
            var click = Find(controllerType, "Click", new[] { typeof(MouseButtons) }, out broken);
            if (click == null) return null;
            if (!ReturnsSyncTaskBool(moveMouse, name, out broken)) return null;
            if (!ReturnsSyncTaskBool(click, name, out broken)) return null;

            return new InputHumanizerLink
            {
                ControllerType = controllerType,
                MoveMouse = Expression.Lambda<Func<object, Vector2, SyncTask<bool>>>(CallWith(ctl, moveMouse, pos), ctl, pos).Compile(),
                Click = Expression.Lambda<Func<object, MouseButtons, SyncTask<bool>>>(CallWith(ctl, click, button), ctl, button).Compile(),
            };
        }
        catch (Exception ex)
        {
            broken = $"binding {name}: {ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    private static bool ReturnsSyncTaskBool(MethodInfo method, string typeName, out string? broken)
    {
        broken = null;
        if (method.ReturnType == typeof(SyncTask<bool>)) return true;
        broken = $"{typeName}: {Signature(method)} does not return SyncTask<bool>";
        return false;
    }

    /// <summary>A public instance method <paramref name="method"/> whose leading parameters take
    /// <paramref name="args"/> and whose other parameters are optional.</summary>
    private static MethodInfo? Find(Type type, string method, Type[] args, out string? broken)
    {
        broken = null;
        var candidates = new[] { type }.Concat(type.GetInterfaces())
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            .Where(m => m.Name == method && !m.IsGenericMethodDefinition)
            .ToList();
        foreach (var m in candidates)
        {
            var ps = m.GetParameters();
            if (ps.Length < args.Length) continue;
            var fits = true;
            for (var i = 0; i < ps.Length && fits; i++)
                fits = i < args.Length ? Accepts(ps[i].ParameterType, args[i]) : ps[i].IsOptional;
            if (fits) return m;
        }

        var wanted = $"{method}({string.Join(", ", args.Select(a => a.Name))})";
        broken = candidates.Count == 0
            ? $"{type.FullName}: no public method {method} (wanted {wanted})"
            : $"{type.FullName}: no {method} overload takes {wanted}; found {string.Join("; ", candidates.Select(Signature).Distinct())}";
        return null;
    }

    private static bool Accepts(Type param, Type arg) =>
        param.IsAssignableFrom(arg) || Nullable.GetUnderlyingType(param) == arg;

    private static string Signature(MethodInfo m) =>
        $"{TypeName(m.ReturnType)} {m.Name}({string.Join(", ", m.GetParameters().Select(p => TypeName(p.ParameterType) + (p.IsOptional ? " = default" : "")))})";

    private static string TypeName(Type t)
    {
        if (Nullable.GetUnderlyingType(t) is { } u)
            return TypeName(u) + "?";
        if (!t.IsGenericType)
            return t.Name;
        var name = t.Name;
        var tick = name.IndexOf((char)96);
        return $"{name[..tick]}<{string.Join(", ", t.GetGenericArguments().Select(TypeName))}>";
    }

    /// <summary>The call with the given leading arguments and every other parameter at its declared default.</summary>
    private static Expression CallWith(ParameterExpression ctl, MethodInfo m, params ParameterExpression[] given)
    {
        var ps = m.GetParameters();
        var args = new Expression[ps.Length];
        for (var i = 0; i < ps.Length; i++)
        {
            var pt = ps[i].ParameterType;
            if (i < given.Length)
                args[i] = given[i].Type == pt ? given[i] : Expression.Convert(given[i], pt);
            else
            {
                var dv = ps[i].DefaultValue;
                args[i] = dv == null || dv == DBNull.Value || dv == Missing.Value
                    ? Expression.Default(pt)
                    : Expression.Convert(Expression.Constant(dv), pt);
            }
        }

        return Expression.Call(Expression.Convert(ctl, m.DeclaringType!), m, args);
    }
}
