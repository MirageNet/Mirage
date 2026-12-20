using Unity.CompilationPipeline.Common.ILPostProcessing;

namespace Mirage.CodeGen
{
    // Unity 7 throws if a Unity.*.CodeGen assembly has no ILPostProcessor,
    // this assembly is only shared helpers so it needs one that never runs
    internal sealed class PlaceholderILPostProcessor : ILPostProcessor
    {
        public sealed override ILPostProcessor GetInstance() => this;

        public override bool WillProcess(ICompiledAssembly compiledAssembly) => false;

        public override ILPostProcessResult Process(ICompiledAssembly compiledAssembly) => null;
    }
}
