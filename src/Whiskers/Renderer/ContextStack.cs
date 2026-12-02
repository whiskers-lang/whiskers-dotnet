using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace Whiskers;

internal sealed class ContextStack
{
    private readonly List<Frame> _frames;

    internal ContextStack(object? root)
    {
        Root = root;
        _frames = [new Frame(root, null, null)];
    }

    internal object? Root { get; }
    internal object? Current => _frames[^1].Value;

    // Walks past primitive frames to the nearest dictionary/object for context-aware lambdas.
    internal object? NearestObject
    {
        get
        {
            for (int i = _frames.Count - 1; i >= 0; i--)
            {
                var v = _frames[i].Value;
                if (v is not (ValueType or string))
                    return v;
            }
            return _frames[^1].Value;
        }
    }

    internal void Push(object? value, string? alias = null, Dictionary<string, object?>? metadata = null)
        => _frames.Add(new Frame(value, alias, metadata));

    internal void Pop() => _frames.RemoveAt(_frames.Count - 1);

    internal void Select(string path, bool inheritAncestors)
    {
        if (path.Length == 0)
            throw new RenderException("Starting path must not be empty");

        int position = 0;
        while (position < path.Length)
        {
            var (key, index) = ReadSelectionSegment(path, ref position);
            object? value;
            bool found;
            if (key != null)
                found = TryGetProperty(Current, key, out value);
            else if (Current is IList list
                && !(list is Array array && (array.Rank != 1 || array.GetLowerBound(0) != 0))
                && index < list.Count)
            {
                found = true;
                value = list[index];
            }
            else
            {
                value = null;
                found = false;
            }

            if (!found)
                throw new RenderException($"Starting path '{path}' could not be resolved at position {position}");
            Push(value);

            if (position == path.Length) break;
            if (path[position] == '[') continue;
            if (path[position++] != '.' || position == path.Length || path[position] == '[')
                throw new RenderException($"Invalid starting path '{path}'");
        }

        if (!inheritAncestors)
            _frames.RemoveRange(0, _frames.Count - 1);
    }

    private static (string? Key, int Index) ReadSelectionSegment(string path, ref int position)
    {
        int start = position;
        if (path[position] != '[')
        {
            while (position < path.Length && path[position] != '.' && path[position] != '[')
            {
                char c = path[position++];
                if (char.IsWhiteSpace(c) || c is ']' or '"' or '\'' or '\\')
                    throw new RenderException($"Invalid starting path '{path}'");
            }
            if (position == start)
                throw new RenderException($"Invalid starting path '{path}'");
            return (path[start..position], -1);
        }

        position++;
        if (position < path.Length && path[position] is '"' or '\'')
        {
            char quote = path[position++];
            var key = new StringBuilder();
            while (position < path.Length)
            {
                char c = path[position++];
                if (c == quote)
                {
                    if (position == path.Length || path[position++] != ']')
                        break;
                    return (key.ToString(), -1);
                }
                if (c == '\\')
                {
                    if (position == path.Length) break;
                    c = path[position++];
                    if (c != quote && c != '\\') break;
                }
                key.Append(c);
            }
        }
        else
        {
            start = position;
            while (position < path.Length && path[position] >= '0' && path[position] <= '9')
                position++;
            if (position < path.Length && path[position++] == ']'
                && int.TryParse(path[start..(position - 1)], NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                return (null, index);
        }

        throw new RenderException($"Invalid starting path '{path}'");
    }

    internal bool TryResolve(string key, out object? value)
    {
        value = null;

        if (key == ".")           { value = _frames[^1].Value; return true; }
        if (key == "@root")       { value = Root; return true; }
        if (key.StartsWith("@root."))
            return TryResolvePath(Root, key["@root.".Length..], out value);

        // @metadata variables (index, number, first, etc.)
        if (key.StartsWith("@"))
        {
            var metaKey = key[1..];
            var metadataDot = metaKey.IndexOf('.');
            if (metadataDot >= 0)
            {
                var alias = metaKey[..metadataDot];
                metaKey = metaKey[(metadataDot + 1)..];
                for (int i = _frames.Count - 1; i >= 0; i--)
                {
                    if (_frames[i].Alias != alias) continue;
                    return _frames[i].Metadata?.TryGetValue(metaKey, out value) == true;
                }
                return false;
            }
            for (int i = _frames.Count - 1; i >= 0; i--)
                if (_frames[i].Metadata?.TryGetValue(metaKey, out value) == true)
                    return true;
            return false;
        }

        // .name — local lookup in current frame only
        if (key.StartsWith("."))
            return TryResolvePath(_frames[^1].Value, key[1..], out value);

        // alias.rest — named scope lookup takes priority over data keys
        var dot = key.IndexOf('.');
        var firstSeg = dot < 0 ? key : key[..dot];
        var rest = dot < 0 ? null : key[(dot + 1)..];
        for (int i = _frames.Count - 1; i >= 0; i--)
        {
            if (_frames[i].Alias != firstSeg) continue;
            if (rest == null) { value = _frames[i].Value; return true; }
            return TryResolvePath(_frames[i].Value, rest, out value);
        }

        // Normal walk: for dotted paths, find the first frame containing the first segment,
        // then resolve the remainder strictly within that frame's result (no cross-frame fallback).
        if (rest != null)
        {
            for (int i = _frames.Count - 1; i >= 0; i--)
                if (TryGetProperty(_frames[i].Value, firstSeg, out var headVal))
                    return TryResolvePath(headVal, rest, out value);
            return false;
        }

        for (int i = _frames.Count - 1; i >= 0; i--)
            if (TryGetProperty(_frames[i].Value, key, out value))
                return true;

        return false;
    }

    private static bool TryResolvePath(object? obj, string path, out object? value)
    {
        value = obj;
        foreach (var seg in path.Split('.'))
            if (!TryGetProperty(value, seg, out value))
                return false;
        return true;
    }

    private static bool TryGetProperty(object? obj, string key, out object? value)
    {
        value = null;
        if (obj == null) return false;

        if (obj is IDictionary<string, object?> dict)
        {
            // Compare stored keys directly so the dictionary's comparer cannot relax matching.
            foreach (var entry in dict)
            {
                if (!string.Equals(entry.Key, key, StringComparison.Ordinal)) continue;
                value = entry.Value;
                return true;
            }
            return false;
        }

        // Covers Dictionary<string, string>, Dictionary<string, int>, etc.
        if (obj is IDictionary nonGenericDict)
        {
            foreach (DictionaryEntry entry in nonGenericDict)
            {
                if (entry.Key is not string storedKey
                    || !string.Equals(storedKey, key, StringComparison.Ordinal)) continue;
                value = entry.Value;
                return true;
            }
            return false;
        }

        var prop = obj.GetType().GetProperty(key,
            BindingFlags.Public | BindingFlags.Instance);
        if (prop == null) return false;
        value = prop.GetValue(obj);
        return true;
    }

    private readonly record struct Frame(object? Value, string? Alias, Dictionary<string, object?>? Metadata);
}
