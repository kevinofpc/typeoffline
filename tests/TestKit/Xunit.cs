using System.Collections;
using System.Diagnostics;
using System.Reflection;

namespace Xunit
{
    [AttributeUsage(AttributeTargets.Method)]
    public class FactAttribute : Attribute { public string? Skip { get; set; } public string? DisplayName { get; set; } }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class TheoryAttribute : FactAttribute { }

    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    public sealed class InlineDataAttribute : Attribute
    {
        public object?[] Data { get; }
        public InlineDataAttribute(params object?[] data) => Data = data ?? new object?[] { null };
    }

    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    public sealed class MemberDataAttribute : Attribute
    {
        public string MemberName { get; }
        public MemberDataAttribute(string memberName) => MemberName = memberName;
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
    public sealed class TraitAttribute : Attribute
    {
        public string Name { get; }
        public string Value { get; }
        public TraitAttribute(string name, string value) { Name = name; Value = value; }
    }

    public sealed class XunitException : Exception { public XunitException(string m) : base(m) { } }

    public static class Assert
    {
        public static void True(bool c, string? msg = null) { if (!c) throw new XunitException(msg ?? "Expected true"); }
        public static void False(bool c, string? msg = null) { if (c) throw new XunitException(msg ?? "Expected false"); }
        public static void Equal<T>(T expected, T actual)
        {
            if (expected is IEnumerable ea && actual is IEnumerable aa && expected is not string)
            {
                var x = ea.Cast<object?>().ToList(); var y = aa.Cast<object?>().ToList();
                if (!x.SequenceEqual(y))
                    throw new XunitException($"Assert.Equal failed\n  expected: [{string.Join(", ", x)}]\n  actual:   [{string.Join(", ", y)}]");
                return;
            }
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new XunitException($"Assert.Equal failed\n  expected: {Fmt(expected)}\n  actual:   {Fmt(actual)}");
        }
        public static void Equal(double expected, double actual, int precision)
        {
            if (Math.Round(expected, precision) != Math.Round(actual, precision))
                throw new XunitException($"Assert.Equal failed: expected {expected} actual {actual}");
        }
        public static void Equal<T>(IEnumerable<T> expected, IEnumerable<T> actual)
        {
            if (!expected.SequenceEqual(actual))
                throw new XunitException($"Assert.Equal failed\n  expected: [{string.Join(", ", expected)}]\n  actual:   [{string.Join(", ", actual)}]");
        }
        public static void NotEqual<T>(T a, T b) { if (EqualityComparer<T>.Default.Equals(a, b)) throw new XunitException($"Assert.NotEqual failed: {Fmt(a)}"); }
        public static void Null(object? o) { if (o != null) throw new XunitException("Expected null, got " + o); }
        public static void NotNull(object? o) { if (o == null) throw new XunitException("Expected not null"); }
        public static void Empty(IEnumerable c) { if (c.GetEnumerator().MoveNext()) throw new XunitException("Expected empty collection"); }
        public static void NotEmpty(IEnumerable c) { if (!c.GetEnumerator().MoveNext()) throw new XunitException("Expected non-empty collection"); }
        public static void Contains(string expected, string? actual) { if (actual == null || !actual.Contains(expected)) throw new XunitException($"Expected '{actual}' to contain '{expected}'"); }
        public static void DoesNotContain(string expected, string? actual) { if (actual != null && actual.Contains(expected)) throw new XunitException($"Expected '{actual}' not to contain '{expected}'"); }
        public static void Contains<T>(T item, IEnumerable<T> c) { if (!c.Contains(item)) throw new XunitException($"Collection does not contain {Fmt(item)}"); }
        public static void InRange<T>(T v, T low, T high) where T : IComparable<T> { if (v.CompareTo(low) < 0 || v.CompareTo(high) > 0) throw new XunitException($"{v} not in [{low},{high}]"); }
        public static T Throws<T>(Action a) where T : Exception
        {
            try { a(); } catch (T e) { return e; } catch (Exception e) { throw new XunitException($"Expected {typeof(T).Name}, got {e.GetType().Name}"); }
            throw new XunitException($"Expected {typeof(T).Name}, nothing thrown");
        }
        public static void Fail(string msg) => throw new XunitException(msg);
        private static string Fmt(object? o) => o is string s ? "\"" + s + "\"" : o?.ToString() ?? "null";
    }

    /// <summary>简单测试运行器：反射发现 [Fact]/[Theory]，逐个执行，输出结果；可选输出 JUnit 风格汇总。</summary>
    public static class TestRunner
    {
        public static int Run(Assembly asm, string[] args)
        {
            string? filter = args.FirstOrDefault(a => !a.StartsWith("--"));
            var includeTraits = ParseTraits(args, "--trait=");
            var excludeTraits = ParseTraits(args, "--exclude-trait=");
            int pass = 0, fail = 0, skip = 0;
            var failures = new List<string>();
            var sw = Stopwatch.StartNew();
            foreach (var type in asm.GetTypes().Where(t => t.IsClass && !t.IsAbstract).OrderBy(t => t.FullName))
            {
                var classTraits = type.GetCustomAttributes<TraitAttribute>().ToList();
                foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).OrderBy(m => m.Name))
                {
                    var fact = m.GetCustomAttribute<FactAttribute>();
                    if (fact == null) continue;
                    string baseName = type.Name + "." + m.Name;
                    if (filter != null && !baseName.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                    var traits = classTraits.Concat(m.GetCustomAttributes<TraitAttribute>()).ToList();
                    if (includeTraits.Count > 0 && !includeTraits.All(req => traits.Any(t => Matches(t, req)))) continue;
                    if (excludeTraits.Count > 0 && excludeTraits.Any(ex => traits.Any(t => Matches(t, ex)))) continue;
                    var cases = new List<object?[]>();
                    if (fact is TheoryAttribute)
                    {
                        foreach (var d in m.GetCustomAttributes<InlineDataAttribute>()) cases.Add(d.Data);
                        foreach (var md in m.GetCustomAttributes<MemberDataAttribute>())
                        {
                            var mem = (IEnumerable)(type.GetProperty(md.MemberName, BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                                ?? type.GetMethod(md.MemberName, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!);
                            foreach (object?[] row in mem) cases.Add(row);
                        }
                    }
                    else cases.Add(Array.Empty<object?>());
                    foreach (var data in cases)
                    {
                        string name = data.Length == 0 ? baseName : baseName + "(" + string.Join(", ", data.Select(d => d is string s ? "\"" + s + "\"" : d?.ToString() ?? "null")) + ")";
                        if (fact.Skip != null) { skip++; Console.WriteLine("  [SKIP] " + name + " — " + fact.Skip); continue; }
                        try
                        {
                            object? inst = m.IsStatic ? null : Activator.CreateInstance(type);
                            var ps = m.GetParameters();
                            var conv = data.Select((d, i) => d == null ? null : Convert.ChangeType(d, Nullable.GetUnderlyingType(ps[i].ParameterType) ?? ps[i].ParameterType)).ToArray();
                            var r = m.Invoke(inst, conv);
                            if (r is Task t) t.GetAwaiter().GetResult();
                            (inst as IDisposable)?.Dispose();
                            pass++;
                            Console.WriteLine("  [PASS] " + name);
                        }
                        catch (Exception e)
                        {
                            var ex = e is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e;
                            fail++;
                            failures.Add(name + "\n      " + ex.Message.Replace("\n", "\n      "));
                            Console.WriteLine("  [FAIL] " + name + "\n      " + ex.Message.Replace("\n", "\n      "));
                        }
                    }
                }
            }
            Console.WriteLine();
            Console.WriteLine($"{asm.GetName().Name}: 通过 {pass}，失败 {fail}，跳过 {skip}，用时 {sw.Elapsed.TotalSeconds:F1}s");
            if (failures.Count > 0) { Console.WriteLine("失败的测试："); foreach (var f in failures) Console.WriteLine("  - " + f); }
            var report = args.FirstOrDefault(a => a.StartsWith("--report="));
            if (report != null)
                File.WriteAllText(report["--report=".Length..], $"{asm.GetName().Name}\tpass={pass}\tfail={fail}\tskip={skip}\n" + string.Join("\n", failures));
            return fail == 0 ? 0 : 1;
        }

        private static List<(string Name, string Value)> ParseTraits(string[] args, string prefix)
        {
            var list = new List<(string, string)>();
            foreach (var a in args)
            {
                if (!a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var kv = a[prefix.Length..];
                int eq = kv.IndexOf('=');
                if (eq > 0 && eq < kv.Length - 1)
                    list.Add((kv[..eq].Trim(), kv[(eq + 1)..].Trim()));
            }
            return list;
        }

        private static bool Matches(TraitAttribute t, (string Name, string Value) spec) =>
            string.Equals(t.Name, spec.Name, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(t.Value, spec.Value, StringComparison.OrdinalIgnoreCase);
    }
}
