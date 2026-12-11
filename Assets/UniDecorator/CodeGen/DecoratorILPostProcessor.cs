using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Unity.CompilationPipeline.Common.Diagnostics;
using Unity.CompilationPipeline.Common.ILPostProcessing;

namespace UniDecorator.CodeGen
{
    /// <summary>
    /// IL post processor entry point. The assembly name
    /// (Unity.UniDecorator.CodeGen) follows Unity's convention for ILPP
    /// assemblies: names starting with "Unity." and ending with ".CodeGen"
    /// automatically reference Unity.CompilationPipeline.Common.
    ///
    /// Everything the weaver emits is plain IL: the Decorate body is
    /// inlined into the decorated method and every InvocationContext
    /// placeholder use is replaced here, at compile time. The woven code
    /// contains no reflection calls and allocates nothing for the
    /// decorator machinery itself.
    /// </summary>
    public sealed class DecoratorILPostProcessor : ILPostProcessor
    {
        public const string RuntimeAssemblyName = "UniDecorator.Runtime";

        public override ILPostProcessor GetInstance()
        {
            return this;
        }

        public override bool WillProcess(ICompiledAssembly compiledAssembly)
        {
            if (compiledAssembly.Name == RuntimeAssemblyName)
                return false;
            if (compiledAssembly.Name == "Unity.UniDecorator.CodeGen")
                return false;
            return compiledAssembly.References.Any(r =>
                Path.GetFileNameWithoutExtension(r) == RuntimeAssemblyName);
        }

        public override ILPostProcessResult Process(ICompiledAssembly compiledAssembly)
        {
            var messages = new List<DiagnosticMessage>();
            if (!WillProcess(compiledAssembly))
                return new ILPostProcessResult(null, messages);

            var resolver = new PostProcessorAssemblyResolver(compiledAssembly);
            try
            {
                var pdbData = compiledAssembly.InMemoryAssembly.PdbData;
                var hasSymbols = pdbData != null && pdbData.Length > 0;

                var readerParameters = new ReaderParameters(ReadingMode.Immediate)
                {
                    AssemblyResolver = resolver,
                    InMemory = true,
                };

                // The input streams must stay open for the whole process:
                // Cecil reads method bodies and metadata from them while
                // weaving and writing, even in Immediate mode. (Unity's own
                // IL post processors keep them alive the same way.)
                //
                // Symbols are read and rewritten together with the assembly
                // (the Jobs/Burst approach): returning a modified PE with
                // the original PDB makes the next IL post processor in the
                // chain throw SymbolsNotMatchingException.
                using (var stream = new MemoryStream(compiledAssembly.InMemoryAssembly.PeData))
                using (var symbolStream = hasSymbols ? new MemoryStream(pdbData) : null)
                {
                    if (hasSymbols)
                    {
                        // ReadSymbols must be set explicitly: Cecil ignores
                        // SymbolReaderProvider/SymbolStream without it, which
                        // would silently drop every sequence point when the
                        // PDB is written back.
                        readerParameters.ReadSymbols = true;
                        readerParameters.SymbolReaderProvider = new PortablePdbReaderProvider();
                        readerParameters.SymbolStream = symbolStream;
                    }

                    var assembly = AssemblyDefinition.ReadAssembly(stream, readerParameters);
                    using (assembly)
                    {
                        var weaver = new DecoratorWeaver(assembly.MainModule, messages);
                        var changed = weaver.Process();
                        if (weaver.HasFatalError)
                        {
                            // A method failed halfway through weaving, so the
                            // in-memory assembly may be partially mutated.
                            // Return the original assembly untouched instead
                            // of shipping a half-woven one.
                            return new ILPostProcessResult(null, messages);
                        }
                        if (!changed)
                            return new ILPostProcessResult(null, messages);

                        using (var outStream = new MemoryStream())
                        using (var outSymbolStream = hasSymbols ? new MemoryStream() : null)
                        {
                            var writerParameters = new WriterParameters { WriteSymbols = hasSymbols };
                            if (hasSymbols)
                            {
                                writerParameters.SymbolWriterProvider = new PortablePdbWriterProvider();
                                writerParameters.SymbolStream = outSymbolStream;
                            }
                            assembly.Write(outStream, writerParameters);
                            // Note: sequence points of decorated methods are
                            // lost (their bodies are moved and the Decorate
                            // body is transplanted); other methods keep theirs.
                            return new ILPostProcessResult(
                                new InMemoryAssembly(
                                    outStream.ToArray(),
                                    hasSymbols ? outSymbolStream.ToArray() : pdbData),
                                messages);
                        }
                    }
                }
            }
            finally
            {
                resolver.Dispose();
            }
        }
    }

    /// <summary>
    /// Resolves referenced assemblies from the paths Unity hands to the
    /// post processor (same approach as Unity's own ILPP samples).
    /// </summary>
    internal sealed class PostProcessorAssemblyResolver : IAssemblyResolver
    {
        private readonly Dictionary<string, string> _pathByName = new Dictionary<string, string>();
        private readonly Dictionary<string, AssemblyDefinition> _cache = new Dictionary<string, AssemblyDefinition>();
        private readonly List<string> _directories = new List<string>();

        public PostProcessorAssemblyResolver(ICompiledAssembly compiledAssembly)
        {
            foreach (var reference in compiledAssembly.References)
            {
                var name = Path.GetFileNameWithoutExtension(reference);
                if (!string.IsNullOrEmpty(name) && !_pathByName.ContainsKey(name))
                    _pathByName.Add(name, reference);
                var dir = Path.GetDirectoryName(reference);
                if (!string.IsNullOrEmpty(dir) && !_directories.Contains(dir))
                    _directories.Add(dir);
            }
        }

        public AssemblyDefinition Resolve(AssemblyNameReference name)
        {
            return Resolve(name, new ReaderParameters(ReadingMode.Deferred) { AssemblyResolver = this });
        }

        public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            if (_cache.TryGetValue(name.Name, out var cached))
                return cached;

            string path;
            if (!_pathByName.TryGetValue(name.Name, out path))
            {
                foreach (var dir in _directories)
                {
                    var candidate = Path.Combine(dir, name.Name + ".dll");
                    if (File.Exists(candidate))
                    {
                        path = candidate;
                        break;
                    }
                }
            }
            if (path == null)
                return null;

            parameters = parameters ?? new ReaderParameters();
            parameters.AssemblyResolver = this;
            parameters.InMemory = true;
            // Read through memory, not the file path: a deferred reader
            // holding the .dll file open can block Bee from overwriting
            // that artifact on Windows ("process cannot access the file").
            var definition = AssemblyDefinition.ReadAssembly(
                new MemoryStream(File.ReadAllBytes(path)), parameters);
            _cache[name.Name] = definition;
            return definition;
        }

        public void Dispose()
        {
            foreach (var definition in _cache.Values)
                definition.Dispose();
            _cache.Clear();
        }
    }
}
