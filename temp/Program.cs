using System.Reflection;
using Azure.AI.DocumentIntelligence;

var optType = typeof(AnalyzeDocumentOptions);
Console.WriteLine("--- AnalyzeDocumentOptions constructors ---");
foreach (var c in optType.GetConstructors())
    Console.WriteLine("ctor(" + string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ")");
Console.WriteLine("--- AnalyzeDocumentOptions properties ---");
foreach (var p in optType.GetProperties()) Console.WriteLine(p.Name + " : " + p.PropertyType.Name);

var t = typeof(DocumentIntelligenceClient);
Console.WriteLine("--- AnalyzeDocument methods ---");
var methods = t.GetMethods().Where(m => m.Name.Contains("AnalyzeDocument"));
foreach (var m in methods)
    Console.WriteLine(m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ")");
