using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag.Embeddings;
using Hermaeus.Rag.Storage;
using Hermaeus.Rag.Retrieval;
using Hermaeus.Voice;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Hermaeus.Services;

internal enum LlamaProbeFailureKind
{
    None,
    CouldNotStart,
    TimedOut,
    NonZeroExit,
    IdentityUnverified
}

internal enum LlamaVersionComparison
{
    Current,
    Outdated,
    Incomparable
}
