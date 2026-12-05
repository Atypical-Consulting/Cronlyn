using System.Text.Json;

namespace Cronlyn.Api;

/// <summary>
/// The OpenAPI 3.1 document of the HTTP API, written once from <see cref="ApiRoutes.All"/>: every route with its operation id, its arguments
/// (path, query or JSON body, unknown members refused), its answers and the problem details of its errors.
/// </summary>
internal static class ApiDocument
{
    public static byte[] Write(string basePath)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("openapi", "3.1.1");
            json.WriteStartObject("info");
            json.WriteString("title", "Cronlyn API");
            json.WriteString("version", "v1");
            json.WriteString("description", "The scheduler's operations over HTTP and JSON. See https://atypical-consulting.github.io/Cronlyn/docs/api.html.");
            json.WriteEndObject();
            json.WriteStartArray("servers");
            json.WriteStartObject();
            json.WriteString("url", basePath);
            json.WriteEndObject();
            json.WriteEndArray();
            WriteSecurity(json);

            json.WriteStartObject("paths");
            foreach (var path in ApiRoutes.All.GroupBy(r => r.Path, StringComparer.Ordinal))
            {
                json.WriteStartObject(path.Key);
                foreach (var route in path)
                {
                    WriteOperation(json, route);
                }

                json.WriteEndObject();
            }

            json.WriteEndObject();
            WriteComponents(json);
            json.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static void WriteOperation(Utf8JsonWriter json, ApiRoute route)
    {
        json.WriteStartObject(route.Method.ToLowerInvariant());
        json.WriteString("operationId", route.OperationId);
        json.WriteString("summary", route.Summary);

        json.WriteStartArray("parameters");
        if (route.RouteArgument is not null)
        {
            WriteParameter(json, route.Path.Contains("{id}", StringComparison.Ordinal) ? "id" : "name", "path", ArgumentType.String, required: true);
        }

        if (!route.HasBody)
        {
            foreach (var (name, type) in route.Arguments)
            {
                WriteParameter(json, type == ArgumentType.Tags ? ApiPipeline.TagParameter : name, "query", type, required: false);
            }
        }

        json.WriteEndArray();

        if (route.HasBody)
        {
            json.WriteStartObject("requestBody");
            json.WriteBoolean("required", true);
            json.WriteStartObject("content");
            json.WriteStartObject("application/json");
            json.WriteStartObject("schema");
            json.WriteString("type", "object");
            json.WriteBoolean("additionalProperties", false);
            json.WriteStartObject("properties");
            foreach (var (name, type) in route.Arguments)
            {
                json.WritePropertyName(name);
                WriteSchema(json, type);
            }

            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        }

        json.WriteStartObject("responses");
        if (route.StreamAsync is not null)
        {
            WriteResponse(json, "200", "Server-Sent Events: one 'job' event per change, its id a resume cursor, its data a job event in JSON; ': ping' every 15 seconds.", "text/event-stream", null);
        }
        else
        {
            WriteResponse(json, "200", "The answer.", "application/json", null);
        }

        if (route.Method == "PUT" || route.OperationId == Cronlyn.Remote.OperationIds.ScheduleJobs)
        {
            WriteResponse(json, "201", "Created: the answer.", "application/json", null);
        }

        if (route.Method != "GET")
        {
            WriteResponse(json, "202", "Held for approval: nothing changed; send the same request again with approvalRequestId once a person approves it.", "application/json", "ApprovalRequired");
        }

        json.WriteStartObject("401");
        json.WriteString("description", "No valid credentials.");
        json.WriteEndObject();
        WriteResponse(json, "default", "A Cronlyn error: its code, message and fix.", "application/problem+json", "Problem");
        json.WriteEndObject();

        json.WriteEndObject();
    }

    private static void WriteParameter(Utf8JsonWriter json, string name, string where, ArgumentType type, bool required)
    {
        json.WriteStartObject();
        json.WriteString("name", name);
        json.WriteString("in", where);
        json.WriteBoolean("required", required);
        json.WritePropertyName("schema");
        if (type == ArgumentType.Tags)
        {
            // Repeatable, one key:value pair each.
            json.WriteStartObject();
            json.WriteString("type", "array");
            json.WriteStartObject("items");
            json.WriteString("type", "string");
            json.WriteString("pattern", "^[^:]+:.+$");
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteBoolean("explode", true);
        }
        else
        {
            WriteSchema(json, type);
        }

        json.WriteEndObject();
    }

    private static void WriteSchema(Utf8JsonWriter json, ArgumentType type)
    {
        json.WriteStartObject();
        switch (type)
        {
            case ArgumentType.Integer:
                json.WriteString("type", "integer");
                break;
            case ArgumentType.Boolean:
                json.WriteString("type", "boolean");
                break;
            case ArgumentType.DateTime:
                json.WriteString("type", "string");
                json.WriteString("format", "date-time");
                break;
            case ArgumentType.String:
                json.WriteString("type", "string");
                break;
            case ArgumentType.Tags:
                json.WriteString("type", "object");
                json.WriteStartObject("additionalProperties");
                json.WriteString("type", "string");
                json.WriteEndObject();
                break;
            case ArgumentType.Json:
            default:
                break; // any JSON value
        }

        json.WriteEndObject();
    }

    private static void WriteResponse(Utf8JsonWriter json, string status, string description, string contentType, string? schema)
    {
        json.WriteStartObject(status);
        json.WriteString("description", description);
        json.WriteStartObject("content");
        json.WriteStartObject(contentType);
        json.WriteStartObject("schema");
        if (schema is not null)
        {
            json.WriteString("$ref", $"#/components/schemas/{schema}");
        }
        else
        {
            json.WriteString("type", "object");
        }

        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void WriteSecurity(Utf8JsonWriter json)
    {
        json.WriteStartArray("security");
        foreach (var scheme in (string[])["apiKey", "bearer"])
        {
            json.WriteStartObject();
            json.WriteStartArray(scheme);
            json.WriteEndArray();
            json.WriteEndObject();
        }

        json.WriteEndArray();
    }

    private static void WriteComponents(Utf8JsonWriter json)
    {
        json.WriteStartObject("components");
        json.WriteStartObject("securitySchemes");
        json.WriteStartObject("apiKey");
        json.WriteString("type", "apiKey");
        json.WriteString("in", "header");
        json.WriteString("name", CronlynApiKeys.Header);
        json.WriteEndObject();
        json.WriteStartObject("bearer");
        json.WriteString("type", "http");
        json.WriteString("scheme", "bearer");
        json.WriteString("description", "A Cronlyn API key, or a token of the application's own scheme.");
        json.WriteEndObject();
        json.WriteEndObject();

        json.WriteStartObject("schemas");
        json.WriteStartObject("ApprovalRequired");
        json.WriteString("type", "object");
        json.WriteStartObject("properties");
        json.WriteStartObject("approvalRequestId");
        json.WriteString("type", "integer");
        json.WriteEndObject();
        json.WriteStartObject("message");
        json.WriteString("type", "string");
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();

        json.WriteStartObject("Problem");
        json.WriteString("type", "object");
        json.WriteStartObject("properties");
        foreach (var name in (string[])["type", "title", "detail", "code", "fix", "instance"])
        {
            json.WriteStartObject(name);
            json.WriteString("type", "string");
            json.WriteEndObject();
        }

        json.WriteStartObject("status");
        json.WriteString("type", "integer");
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
    }
}
