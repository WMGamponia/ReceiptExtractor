namespace ReceiptExtractor.Api.Analyst;

/// <summary>What a model call is for (logged lower-case: sql, answer, judge).</summary>
public enum LlmTask { Sql, Answer, Judge }

/// <summary>One chat message; Role is system, user or assistant.</summary>
public sealed record ChatMessage(string Role, string Content);

/// <summary>The model's text and the tokens it used (0 when the provider doesn't say).</summary>
public sealed record ChatCompletion(string Content, int TokensIn, int TokensOut);

/// <summary>The provider can't be used right now: not running, model missing, too slow or a server error.</summary>
public sealed class LlmUnavailableException(string message) : Exception(message);

/// <summary>The provider answered, but with nothing usable.</summary>
public sealed class LlmException(string message) : Exception(message);
