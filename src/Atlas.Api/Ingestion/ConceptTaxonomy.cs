using System.Text.RegularExpressions;
using Atlas.Api.Research;

namespace Atlas.Api.Ingestion;

/// <summary>The research tree contains concepts; individual evidence artifacts remain attached notes.</summary>
public static class ConceptTaxonomy
{
    public static readonly HashSet<string> Categories = ["domain", "problem", "methodFamily", "method", "investigation"];
    public static readonly HashSet<string> NoteKinds = ["finding", "hypothesis", "decision", "rejectedApproach", "openQuestion", "contradiction", "nextStep", "experiment", "benchmark", "paper"];

    public static string Require(string? value)
    {
        var category = value ?? "investigation";
        if (!Categories.Contains(category)) throw AtlasProblem.Invalid("Use a concept category: domain, problem, methodFamily, method, or investigation.");
        return category;
    }

    public static string LocalCategory(string title, int depth = 0)
    {
        var text = title.Trim();
        if (Regex.IsMatch(text, @"^(?:domain\s*[:—-]\s*)|\b(?:physics|mathematics|biology|chemistry|computer science|materials science|engineering|mechanics|simulation|rendering)\b", RegexOptions.IgnoreCase)) return "domain";
        if (Regex.IsMatch(text, @"^(?:problem\s*[:—-]\s*)|\b(?:problem|challenge|stability|convergence|collision|contact|jitter|fracture|relaxation|deformation)\b", RegexOptions.IgnoreCase)) return "problem";
        if (Regex.IsMatch(text, @"^(?:method family\s*[:—-]\s*)|\b(?:methods|approaches|solvers|techniques|frameworks|families|constraints)\b", RegexOptions.IgnoreCase)) return "methodFamily";
        if (Regex.IsMatch(text, @"^(?:method\s*[:—-]\s*)|\b(?:xpbd|pbd|fem|mpm|sph|verlet|jacobi|gauss.seidel|finite element|finite volume|position.based|shape matching|projective dynamics|newton|implicit euler)\b", RegexOptions.IgnoreCase)) return "method";
        if (Regex.IsMatch(text, @"^(?:investigation\s*[:—-]\s*)|\b(?:investigation|comparison|evaluation|study|research|exploration|prototype)\b", RegexOptions.IgnoreCase)) return "investigation";
        return depth == 0 ? "domain" : "investigation";
    }

    public static string? ArtifactKind(string title)
    {
        var match = Regex.Match(title.Trim(), @"^(?:\d+[.)]\s*)?(experiment|benchmark|paper|decision|finding|observation|hypothesis|rejected approach|open question|contradiction|next step)(?:\s*[:—-]|\s+\d+\b|\s*$)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() switch
        {
            "experiment" => "experiment", "benchmark" => "benchmark", "paper" => "paper", "decision" => "decision",
            "hypothesis" => "hypothesis", "rejected approach" => "rejectedApproach", "open question" => "openQuestion",
            "contradiction" => "contradiction", "next step" => "nextStep", _ => "finding"
        } : null;
    }
}
