using Hermaeus.Rag.Chunking;
using Hermaeus.Rag.Embeddings;
using Hermaeus.Rag.Models;
using Hermaeus.Rag.Retrieval;
using Hermaeus.Rag.Storage;
using Hermaeus.Core.Services;
using System.Security.Cryptography;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Hermaeus.Rag.Pipeline;

public record IngestProgress(
    string Stage,
    int Done,
    int Total,
    string Detail = "",
    int OverallDone = 0,
    int OverallTotal = 0,
    string OverallDetail = "");
