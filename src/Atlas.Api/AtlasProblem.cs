namespace Atlas.Api;

public sealed class AtlasProblem(int status, string title, string detail) : Exception(detail)
{
    public int Status { get; } = status;
    public string Title { get; } = title;
    public static AtlasProblem NotFound(string what) => new(404, "Not found", $"{what} was not found.");
    public static AtlasProblem Invalid(string detail) => new(400, "Invalid request", detail);
    public static AtlasProblem Conflict(string detail) => new(409, "Action unavailable", detail);
    public static AtlasProblem Unauthorized() => new(401, "Connection required", "Use an active ATLAS project token.");
}
