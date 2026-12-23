// Prints a managed DLL's assembly references in `monodis --assemblyref` format, for machines without Mono.
// Usage: dotnet run tools/asmrefs.cs -- <path-to-dll>
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

using var pe = new PEReader(File.OpenRead(args[0]));
var md = pe.GetMetadataReader();
int i = 1;
foreach (var handle in md.AssemblyReferences)
{
    var r = md.GetAssemblyReference(handle);
    Console.WriteLine($"{i++}: Version={r.Version}");
    Console.WriteLine($"\tName={md.GetString(r.Name)}");
}
