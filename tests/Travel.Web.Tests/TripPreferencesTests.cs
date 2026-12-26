using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Web;
using Travel.Web.Pages;

namespace Travel.Web.Tests;

[TestClass]
public sealed class TripPreferencesTests
{
    [TestMethod]
    public void Supported_preferences_round_trip_without_changing_shape_or_content()
    {
        foreach (var json in new[]
        {
            "\"vegetarian\"", "\"quiet, relaxed\"", "\"[literal]\"", "\"\\\"quoted\\\"\"", "\"  padded  \"", "\"line\\r\\nnext\"", "\"tab\\tvalue\"",
            "\"quiet\\nrelaxed\"", "\"quiet\\rrelaxed\"", "\"quiet\\r\\nrelaxed\"",
            "[\"vegetarian\"]", "[\"vegetarian\",\"relaxed\"]", "[\"quiet, relaxed\",\"window seat\"]",
            "[\"[literal]\",\"with spaces\"]", "[\"line\\r\\nnext\",\"relaxed\"]", "[\"line\\nnext\"]", "[\"tab\\tvalue\"]",
            "[\"quiet\\nrelaxed\",\"window seat\"]", "[\"window seat\",\"quiet\\r\\nrelaxed\"]",
            "[]", "{\"dietary\":\"vegetarian\",\"pace\":\"relaxed\"}", "{\n\"pace\":\"quiet\\nrelaxed\"\n}", "{}"
        })
        {
            var original = JsonSerializer.Deserialize<JsonElement>(json);
            var input = TripPreferences.Format(original);
            Assert.IsFalse(input!.Contains('\r') || input.Contains('\n'), json);
            Assert.IsTrue(TripPreferences.TryParse(input, original, out var result, out var error), json);
            Assert.IsNull(error, json);
            Assert.AreEqual(JsonSerializer.Serialize(original), JsonSerializer.Serialize(result), json);
        }
        Assert.AreEqual("vegetarian", TripPreferences.Format(JsonSerializer.SerializeToElement("vegetarian")));
        Assert.AreEqual("vegetarian, relaxed", TripPreferences.Format(JsonSerializer.SerializeToElement(new[] { "vegetarian", "relaxed" })));
        Assert.AreEqual("\"line\\r\\nnext\"", TripPreferences.Format(JsonSerializer.SerializeToElement("line\r\nnext")));
        Assert.AreEqual("[\"line\\nnext\",\"relaxed\"]", TripPreferences.Format(JsonSerializer.SerializeToElement(new[] { "line\nnext", "relaxed" })));
        Assert.AreEqual("\"quiet\\nrelaxed\"", TripPreferences.Format(JsonSerializer.SerializeToElement("quiet\nrelaxed")));
        Assert.AreEqual("\"quiet\\rrelaxed\"", TripPreferences.Format(JsonSerializer.SerializeToElement("quiet\rrelaxed")));
        Assert.AreEqual("\"quiet\\r\\nrelaxed\"", TripPreferences.Format(JsonSerializer.SerializeToElement("quiet\r\nrelaxed")));
    }

    [TestMethod]
    public void New_preferences_keep_comma_list_behavior_and_explicit_json_can_change_shape()
    {
        Assert.IsTrue(TripPreferences.TryParse(" vegetarian, , relaxed ", null, out var list, out _));
        CollectionAssert.AreEqual(new[] { "vegetarian", "relaxed" }, list!.Value.EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.IsTrue(TripPreferences.TryParse("vegetarian, relaxed", JsonSerializer.SerializeToElement("vegetarian"), out var scalar, out _));
        Assert.AreEqual("vegetarian, relaxed", scalar!.Value.GetString());
        Assert.IsTrue(TripPreferences.TryParse("[\"vegetarian\",\"relaxed\"]", JsonSerializer.SerializeToElement("vegetarian"), out var explicitList, out _));
        Assert.AreEqual(JsonValueKind.Array, explicitList!.Value.ValueKind);
        Assert.IsTrue(TripPreferences.TryParse("\"vegetarian\"", JsonSerializer.SerializeToElement(new[] { "vegetarian" }), out var explicitScalar, out _));
        Assert.AreEqual("vegetarian", explicitScalar!.Value.GetString());
        Assert.IsTrue(TripPreferences.TryParse("  ", JsonSerializer.SerializeToElement("vegetarian"), out var cleared, out _));
        Assert.IsNull(cleared);
        Assert.IsNull(TripPreferences.Format(JsonSerializer.SerializeToElement<object?>(null)));
    }

    [TestMethod]
    public void Malformed_or_unsupported_json_produces_a_validation_error_without_echoing_input()
    {
        foreach (var input in new[] { "{\"pace\":", "[\"vegetarian\",]", "\"unfinished", "{invalid sentinel}", "[\"valid\",3]", "{\"pace\":true}", "[null]" })
        {
            Assert.IsFalse(TripPreferences.TryParse(input, null, out var value, out var error), input);
            Assert.IsNull(value, input);
            Assert.IsFalse(string.IsNullOrWhiteSpace(error), input);
            Assert.IsFalse(error!.Contains("sentinel"), input);
        }
    }

    [TestMethod]
    public async Task Settings_show_preference_validation_without_sending_and_allow_a_corrected_save()
    {
        var requests = new List<string>();
        var current = JsonSerializer.SerializeToElement("quiet\nrelaxed");
        var handler = new StubHandler(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add(path);
            string body;
            if (path == "/api/v1/auth/session") body = """{"userId":"synthetic","csrfToken":"synthetic-csrf"}""";
            else if (path == "/api/v1/trips/dashboard")
                body = """{"trips":[{"id":"trip","slug":"trip","title":"Synthetic","revision":1,"role":"editor","state":"unscheduled"}],"upcoming":[],"active":[],"archived":[],"unscheduled":[{"id":"trip","slug":"trip","title":"Synthetic","revision":1,"role":"editor","state":"unscheduled"}],"past":[]}""";
            else
            {
                if (request.Method == HttpMethod.Patch)
                {
                    using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    current = payload.RootElement.GetProperty("preferences").Clone();
                }
                body = JsonSerializer.Serialize(new { id = "trip", slug = "trip", title = "Synthetic", revision = 1, role = "editor",
                    state = "unscheduled", preferences = current });
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") };
        using var services = new ServiceCollection().AddSingleton(http).BuildServiceProvider();
        await using var renderer = new PageRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = renderer.Mount<Trips>();
            await renderer.Render(page);
            await renderer.Event(page, "button", "Manage", "onclick", new MouseEventArgs());
            Assert.AreEqual("\"quiet\\nrelaxed\"", renderer.Attribute(page, "input", "preferences", "value"));
            await renderer.Event(page, "form", "preferences", "onsubmit", EventArgs.Empty);
            Assert.AreEqual(JsonValueKind.String, current.ValueKind);
            Assert.AreEqual("quiet\nrelaxed", current.GetString());
            requests.Clear();

            await renderer.Event(page, "input", "preferences", "onchange", new ChangeEventArgs { Value = "{\"pace\":" });
            await renderer.Event(page, "form", "preferences", "onsubmit", EventArgs.Empty);

            Assert.IsTrue(renderer.HasText(page, "Enter valid JSON for preferences, or separate items with commas."));
            Assert.AreEqual("true", renderer.Attribute(page, "input", "preferences", "aria-invalid"));
            Assert.AreEqual("preferences-hint preferences-error", renderer.Attribute(page, "input", "preferences", "aria-describedby"));
            Assert.AreEqual("{\"pace\":", renderer.Attribute(page, "input", "preferences", "value"));
            Assert.AreEqual(0, requests.Count);

            await renderer.Event(page, "input", "preferences", "onchange", new ChangeEventArgs { Value = "{\"pace\":\"relaxed\"}" });
            await renderer.Event(page, "form", "preferences", "onsubmit", EventArgs.Empty);

            Assert.AreEqual("relaxed", current.GetProperty("pace").GetString());
            CollectionAssert.AreEqual(new[] { "/api/v1/auth/session", "/api/v1/trips/trip/settings",
                "/api/v1/trips/dashboard", "/api/v1/trips/trip" }, requests);
            Assert.IsFalse(renderer.HasText(page, "Enter valid JSON for preferences, or separate items with commas."));
            Assert.AreEqual("false", renderer.Attribute(page, "input", "preferences", "aria-invalid"));
            Assert.AreEqual("{\"pace\":\"relaxed\"}", renderer.Attribute(page, "input", "preferences", "value"));
        });
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }

#pragma warning disable BL0006
    private sealed class PageRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override void HandleException(Exception exception) => throw exception;
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public int Mount<T>() where T : IComponent => AssignRootComponentId(InstantiateComponent(typeof(T)));
        public Task Render(int id) => RenderRootComponentAsync(id, ParameterView.Empty);

        public Task Event(int id, string element, string marker, string name, EventArgs args)
        {
            var attribute = Attributes(id, element, marker).Single(item => item.AttributeName == name);
            return DispatchEventAsync(attribute.AttributeEventHandlerId, null, args);
        }

        public string? Attribute(int id, string element, string marker, string name) =>
            Attributes(id, element, marker).Single(item => item.AttributeName == name).AttributeValue?.ToString();

        public bool HasText(int id, string value) => Frames(id).Any(frame => frame.FrameType == RenderTreeFrameType.Text && frame.TextContent == value);

        private RenderTreeFrame[] Attributes(int id, string element, string marker)
        {
            var frames = Frames(id);
            for (var index = 0; index < frames.Length; index++)
            {
                var frame = frames[index];
                if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != element) continue;
                if (!frames.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).Any(item =>
                    item.FrameType == RenderTreeFrameType.Text && item.TextContent == marker ||
                    item.FrameType == RenderTreeFrameType.Attribute && item.AttributeName == "id" && Equals(item.AttributeValue, marker))) continue;
                return frames.Skip(index + 1).TakeWhile(item => item.FrameType == RenderTreeFrameType.Attribute).ToArray();
            }
            throw new InvalidOperationException($"No {element} found for {marker}.");
        }

        private RenderTreeFrame[] Frames(int id)
        {
            var frames = GetCurrentRenderTreeFrames(id);
            return frames.Array.Take(frames.Count).ToArray();
        }
    }
#pragma warning restore BL0006
}
