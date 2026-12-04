using System.Reflection;
namespace Ezra.Tests;
public static class Program
{
    public static async Task<int> Main()
    {
        int pass = 0, fail = 0;
        foreach (var type in Assembly.GetExecutingAssembly().GetTypes().Where(t => t.Name.EndsWith("Tests")))
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.GetParameters().Length == 0))
        {
            try { if (method.Invoke(null, null) is Task task) await task; Console.WriteLine($"PASS {type.Name}.{method.Name}"); pass++; }
            catch (Exception e) { Console.WriteLine($"FAIL {type.Name}.{method.Name}: {(e.InnerException ?? e).Message}"); fail++; }
        }
        Console.WriteLine($"{pass} passed, {fail} failed"); return fail == 0 && pass > 0 ? 0 : 1;
    }
}
public static class Check
{
    public static void True(bool value, string message = "Expected true") { if (!value) throw new Exception(message); }
    public static void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected '{expected}', got '{actual}'"); }
    public static void Throws<T>(Action action) where T : Exception { try { action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}"); }
}
