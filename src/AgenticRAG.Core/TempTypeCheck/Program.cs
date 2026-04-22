using System;
using System.Linq;
using Azure.AI.DocumentIntelligence;

public class Program
{
    public static void Main()
    {
        var types = typeof(DocumentIntelligenceClient).Assembly.GetExportedTypes();
        var clientMethods = typeof(DocumentIntelligenceClient).GetMethods().Select(m => m.Name).Distinct().OrderBy(n => n);
        
        Console.WriteLine("Client Methods:");
        foreach (var m in clientMethods.Where(m => m.Contains("Analyze"))) Console.WriteLine($"  - {m}");

        var matches = types.Where(t => t.Name.Contains("Analyze") || t.Name.Contains("Content")).Select(t => t.Name).OrderBy(n => n);
        Console.WriteLine("\nTypes containing 'Analyze' or 'Content':");
        foreach (var t in matches) Console.WriteLine($"  - {t}");
    }
}
