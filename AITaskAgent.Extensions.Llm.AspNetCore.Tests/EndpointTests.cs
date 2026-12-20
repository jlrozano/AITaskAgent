using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace AITaskAgent.LLM.AspNetCore.Tests;

public sealed class EndpointTests
{
    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static string[] Strings(JsonNode? array) => [.. ((JsonArray)array!).Select(n => (string)n!)];

    [Fact]
    public async Task Root_declares_the_protocol_and_whether_templates_exist()
    {
        await using TestHostKit with = await TestHostKit.StartAsync();
        var (status, body, _) = await with.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("llm-config-protocol/2", (string)body!["protocol"]!);
        Assert.True((bool)body["features"]!["templates"]!);

        await using TestHostKit without = await TestHostKit.StartAsync(templates: false);
        Assert.False((bool)(await without.GetAsync("/")).Body!["features"]!["templates"]!);
        Assert.Equal(HttpStatusCode.NotFound, (await without.GetAsync("/templates")).Status);
    }

    [Fact]
    public async Task Service_types_come_from_DI_one_per_name_sorted_each_with_its_own_schema()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        var (status, body, _) = await host.GetAsync("/service-types");
        Assert.Equal(HttpStatusCode.OK, status);

        JsonArray types = (JsonArray)body!;
        Assert.Equal(["fake-cli", "fake-generic", "fake-key"], types.Select(t => (string)t!["name"]!).ToArray());

        JsonNode key = types.Single(t => (string)t!["name"]! == "fake-key")!;
        Assert.True((bool)key["listsModels"]!);
        Assert.True((bool)key["allowsCustomModel"]!);
        Assert.Equal("ApiKey", (string)key["schema"]!["properties"]!["ApiKey"]!["x-path"]!);
        Assert.True((bool)key["schema"]!["properties"]!["ApiKey"]!["x-secret"]!);
        Assert.Contains("ApiKey", Strings(key["schema"]!["required"]));

        JsonNode cli = types.Single(t => (string)t!["name"]! == "fake-cli")!;
        Assert.False((bool)cli["listsModels"]!);
        Assert.False((bool)cli["allowsCustomModel"]!);
        Assert.Equal("Inference.Options.Token", (string)cli["schema"]!["properties"]!["Token"]!["x-path"]!);
        Assert.DoesNotContain("BaseUrl", Strings(cli["schema"]!["required"]));
        Assert.Equal(["Effort"], Strings(cli["schema"]!["required"]));

        JsonNode generic = types.Single(t => (string)t!["name"]! == "fake-generic")!;
        Assert.Contains("BaseUrl", Strings(generic["schema"]!["required"]));
    }

    [Fact]
    public async Task Service_types_carry_the_reasoning_mark_of_the_schema_as_it_is()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        var (_, body, _) = await host.GetAsync("/service-types");
        JsonArray types = (JsonArray)body!;

        JsonNode cli = types.Single(t => (string)t!["name"]! == "fake-cli")!;
        Assert.Equal(["low", "high"], Strings(cli["schema"]!["properties"]!["Effort"]!["x-reasoning"]));
        Assert.Null(cli["schema"]!["properties"]!["Token"]!["x-reasoning"]);

        JsonNode generic = types.Single(t => (string)t!["name"]! == "fake-generic")!;
        Assert.DoesNotContain(generic["schema"]!["properties"]!.AsObject(), p => p.Value!["x-reasoning"] is not null);
    }

    [Fact]
    public async Task Service_types_carry_the_title_and_description_of_the_schema_only_when_the_service_declares_them()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        var (_, body, _) = await host.GetAsync("/service-types");
        JsonArray types = (JsonArray)body!;

        JsonNode key = types.Single(t => (string)t!["name"]! == "fake-key")!;
        Assert.Equal("Fake key", (string)key["title"]!);
        Assert.Equal("fake key service", (string)key["description"]!);
        Assert.Equal("Fake key", (string)key["schema"]!["title"]!);

        // No title declared: the key is absent (optional in the protocol), not null or empty.
        JsonObject cli = types.Single(t => (string)t!["name"]! == "fake-cli")!.AsObject();
        Assert.False(cli.ContainsKey("title"));
        Assert.Equal("fake cli service", (string)cli["description"]!);

        JsonObject generic = types.Single(t => (string)t!["name"]! == "fake-generic")!.AsObject();
        Assert.False(generic.ContainsKey("title"));
        Assert.Equal("Generic LLM provider.", (string)generic["description"]!);
    }

    [Fact]
    public async Task Get_environment_masks_secrets_of_the_schema_keeps_references_and_sends_an_etag()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        var (status, body, response) = await host.GetAsync("/environment");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.NotNull(response.Headers.ETag);

        Assert.Equal("********", (string)body!["Providers"]!["Main"]!["ApiKey"]!);
        Assert.Equal("${LLM_TEST_KEY}", (string)body["Providers"]!["FromEnv"]!["ApiKey"]!);
        // Secrets of another service are found through ITS schema, at provider and at role level.
        Assert.Equal("********", (string)body["Providers"]!["Cli"]!["Inference"]!["Options"]!["Token"]!);
        Assert.Equal("high", (string)body["Providers"]!["Cli"]!["Inference"]!["Options"]!["Effort"]!);
        Assert.Equal("********", (string)body["Profiles"]!["cli"]!["Inference"]!["Options"]!["Token"]!);
        Assert.True((bool)body["Custom"]!["keep"]!);
        Assert.DoesNotContain("sk-real-main", body.ToJsonString());
        Assert.DoesNotContain("tok-real", body.ToJsonString());
        Assert.DoesNotContain("role-tok", body.ToJsonString());
    }

    [Fact]
    public async Task Get_environment_of_a_missing_file_is_empty()
    {
        await using TestHostKit host = await TestHostKit.StartAsync(initial: null);
        var (status, body, _) = await host.GetAsync("/environment");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty((JsonObject)body!["Providers"]!);
        Assert.Empty((JsonObject)body["Profiles"]!);
    }

    [Fact]
    public async Task Put_keeps_a_masked_secret_stores_a_new_one_and_preserves_the_rest_of_the_file()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        JsonObject env = (JsonObject)(await host.GetAsync("/environment")).Body!;
        env["Providers"]!["FromEnv"]!["ApiKey"] = "sk-new-from-user";
        env["Providers"]!["Main"]!["BaseUrl"] = "http://changed.test";
        ((JsonObject)env["Profiles"]!)["extra"] = Obj("""{ "Provider": "Main", "Model": "m-big" }""");

        var (status, body, _) = await host.PutAsync("/environment", env);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("********", (string)body!["environment"]!["Providers"]!["FromEnv"]!["ApiKey"]!);
        Assert.Empty((JsonArray)body["warnings"]!);

        JsonObject file = JsonNode.Parse(File.ReadAllText(host.ConfigFile))!.AsObject();
        Assert.Equal("Information", (string)file["Logging"]!["Level"]!);
        JsonObject stored = host.StoredSection();
        Assert.Equal("sk-real-main", (string)stored["Providers"]!["Main"]!["ApiKey"]!);
        Assert.Equal("http://changed.test", (string)stored["Providers"]!["Main"]!["BaseUrl"]!);
        Assert.Equal("sk-new-from-user", (string)stored["Providers"]!["FromEnv"]!["ApiKey"]!);
        Assert.Equal("tok-real", (string)stored["Providers"]!["Cli"]!["Inference"]!["Options"]!["Token"]!);
        Assert.Equal("role-tok", (string)stored["Profiles"]!["cli"]!["Inference"]!["Options"]!["Token"]!);
        Assert.True((bool)stored["Custom"]!["keep"]!);
        Assert.Equal("m-big", (string)stored["Profiles"]!["extra"]!["Model"]!);
        Assert.Empty(Directory.GetFiles(host.Dir, "*.tmp"));
    }

    [Fact]
    public async Task A_reference_replaces_a_secret_and_is_not_masked_back()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        JsonObject env = (JsonObject)(await host.GetAsync("/environment")).Body!;
        env["Providers"]!["Main"]!["ApiKey"] = "${OTHER_KEY}";
        var (status, body, _) = await host.PutAsync("/environment", env);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("${OTHER_KEY}", (string)body!["environment"]!["Providers"]!["Main"]!["ApiKey"]!);
        Assert.Equal("${OTHER_KEY}", (string)host.StoredSection()["Providers"]!["Main"]!["ApiKey"]!);
    }

    [Fact]
    public async Task A_mask_with_nothing_stored_is_a_validation_error()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        JsonObject env = (JsonObject)(await host.GetAsync("/environment")).Body!;
        env["Providers"]!["Renamed"] = env["Providers"]!["Main"]!.DeepClone();
        ((JsonObject)env["Providers"]!).Remove("Main");
        ((JsonObject)env["Profiles"]!).Remove("default");
        ((JsonObject)env["Profiles"]!)["default"] = Obj("""{ "Provider": "Renamed", "Model": "m-small" }""");

        var (status, body, _) = await host.PutAsync("/environment", env);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(Strings(body!["errors"]), e => e.Contains("Providers.Renamed.ApiKey") && e.Contains("masked"));
        Assert.Equal("sk-real-main", (string)host.StoredSection()["Providers"]!["Main"]!["ApiKey"]!);
    }

    [Fact]
    public async Task Put_with_a_stale_etag_is_409_and_with_the_current_one_or_star_it_saves()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        var (_, envBody, response) = await host.GetAsync("/environment");
        string etag = TestHostKit.EtagOf(response);
        JsonObject env = (JsonObject)envBody!;

        var stale = await host.PutAsync("/environment", env, ifMatch: "\"deadbeef\"");
        Assert.Equal(HttpStatusCode.Conflict, stale.Status);
        Assert.NotNull(stale.Body!["error"]);

        env["Custom"]!["rev"] = 1;
        var ok = await host.PutAsync("/environment", env, ifMatch: etag);
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        string next = TestHostKit.EtagOf(ok.Response);

        // The first etag is now stale; the new one and * pass.
        Assert.Equal(HttpStatusCode.Conflict, (await host.PutAsync("/environment", env, ifMatch: etag)).Status);
        env["Custom"]!["rev"] = 2;
        Assert.Equal(HttpStatusCode.OK, (await host.PutAsync("/environment", env, ifMatch: next)).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.PutAsync("/environment", env, ifMatch: "*")).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.PutAsync("/environment", env)).Status);
    }

    [Fact]
    public async Task Invalid_body_is_400()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Put, "/environment", "{ not json")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Post, "/environment/validate", "[1]")).Status);
    }

    [Fact]
    public async Task Validate_reports_schema_driven_errors_and_saves_nothing()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        string before = File.ReadAllText(host.ConfigFile);
        JsonObject env = Obj("""
            {
              "Providers": {
                "NoKey": { "ServiceType": "fake-key", "BaseUrl": "http://x" },
                "NoUrl": { "ServiceType": "fake-generic" },
                "CliNoEffort": { "ServiceType": "fake-cli" },
                "Unknown": { "ServiceType": "nope" },
                "Ok": { "ServiceType": "fake-key", "BaseUrl": "http://ok", "ApiKey": "k" },
                "Closed": { "ServiceType": "fake-cli", "Models": [ { "Name": "only" } ], "Inference": { "Options": { "Effort": "low", "Bogus": 1 } } }
              },
              "Profiles": {
                "a": { "Provider": "Missing", "Model": "m" },
                "b": { "Provider": "Ok" },
                "c": { "Provider": "CliNoEffort", "Model": "m" },
                "d": { "Provider": "Closed", "Model": "other" },
                "e": { "Provider": "Ok", "Model": "x", "Fallbacks": [ { "Provider": "Ghost", "Model": "z" } ] }
              },
              "DefaultProfile": "nobody",
              "FallbackProviders": [ { "Provider": "Ok" } ],
              "ProfileDefaults": { "Inference": { "MaxTokens": "many", "Whatever": 1 }, "Other": 1 }
            }
            """);

        var (status, body, _) = await host.PostAsync("/environment/validate", env);
        Assert.Equal(HttpStatusCode.OK, status);
        string[] errors = Strings(body!["errors"]);
        string[] warnings = Strings(body["warnings"]);

        Assert.Contains(errors, e => e.Contains("LLM provider 'NoKey' has no ApiKey configured."));
        Assert.Contains(errors, e => e.Contains("LLM provider 'NoUrl' has no BaseUrl"));
        Assert.Contains(errors, e => e.Contains("LLM provider 'Unknown'") && e.Contains("nope") && e.Contains("fake-cli"));
        Assert.DoesNotContain(errors, e => e.Contains("provider 'Ok' has no"));
        Assert.DoesNotContain(errors, e => e.Contains("has no BaseUrl") && e.Contains("CliNoEffort"));
        // Required Inference property left to the profiles: provider has none, profile c has none.
        Assert.Contains(errors, e => e.Contains("LLM provider 'CliNoEffort' has no Inference.Options.Effort") && e.Contains("profile 'c'"));
        Assert.Contains(errors, e => e.Contains("LLM profile 'a'") && e.Contains("'Missing'") && e.Contains("not configured"));
        Assert.Contains(errors, e => e.Contains("LLM profile 'b' does not declare a Model"));
        Assert.Contains(errors, e => e.Contains("LLM profile 'd' uses model 'other'") && e.Contains("only"));
        Assert.Contains(errors, e => e.Contains("Fallback in profile 'e'") && e.Contains("'Ghost'"));
        Assert.Contains(errors, e => e.Contains("Fallback in FallbackProviders does not declare a Model") || e.Contains("Fallback in FallbackProviders") && e.Contains("Model"));
        Assert.Contains(errors, e => e.Contains("Default LLM profile 'nobody'"));
        Assert.Contains(errors, e => e.Contains("ProfileDefaults.Inference.MaxTokens must be a whole number"));
        Assert.Contains(errors, e => e.Contains("ProfileDefaults.Inference.Whatever is not a typed inference setting"));
        Assert.Contains(errors, e => e.Contains("ProfileDefaults.Other is not a known setting"));
        Assert.Contains(warnings, w => w.Contains("LLM provider 'Closed'") && w.Contains("Bogus") && w.Contains("ignored"));
        Assert.Equal(before, File.ReadAllText(host.ConfigFile));
    }

    [Fact]
    public async Task A_required_inference_property_may_come_from_ProfileDefaults_or_the_profile()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        JsonObject env = Obj("""
            {
              "Providers": { "Cli": { "ServiceType": "fake-cli" } },
              "Profiles": { "default": { "Provider": "Cli", "Model": "m" } },
              "DefaultProfile": "default"
            }
            """);
        Assert.NotEmpty(Strings((await host.PostAsync("/environment/validate", env)).Body!["errors"]));

        env["ProfileDefaults"] = Obj("""{ "Inference": { "Options": { "Effort": "medium" } } }""");
        Assert.Empty(Strings((await host.PostAsync("/environment/validate", env)).Body!["errors"]));

        env.Remove("ProfileDefaults");
        env["Profiles"]!["default"]!["Inference"] = Obj("""{ "Options": { "Effort": "low" } }""");
        Assert.Empty(Strings((await host.PostAsync("/environment/validate", env)).Body!["errors"]));
    }

    [Fact]
    public async Task Variable_references_count_as_values_and_are_not_type_checked()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        JsonObject env = Obj("""
            {
              "Providers": { "Main": { "ServiceType": "fake-key", "BaseUrl": "${LLM_TEST_UNSET_URL}", "ApiKey": "${LLM_TEST_UNSET_KEY}", "Inference": { "MaxTokens": "${LLM_TEST_UNSET_MAX}" } } },
              "Profiles": { "default": { "Provider": "Main", "Model": "m", "Inference": { "Temperature": "${LLM_TEST_UNSET_T}" } } },
              "ProfileDefaults": { "Inference": { "MaxTokens": "${LLM_TEST_UNSET_MAX}" } }
            }
            """);
        var (_, body, _) = await host.PostAsync("/environment/validate", env);
        Assert.Empty(Strings(body!["errors"]));
        Assert.Empty(Strings(body["warnings"]));

        env["Providers"]!["Main"]!["Models"] = Obj("""{ "x": 1 }""");
        Assert.Contains(Strings((await host.PostAsync("/environment/validate", env)).Body!["errors"]), e => e.Contains("Models must be a list"));
    }

    [Fact]
    public async Task A_custom_model_outside_the_provider_list_is_a_warning_for_open_services()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        JsonObject env = Obj("""
            {
              "Providers": { "Main": { "ServiceType": "fake-key", "BaseUrl": "http://m", "ApiKey": "k", "Models": [ { "Name": "m1" } ] } },
              "Profiles": { "default": { "Provider": "Main", "Model": "m2" } }
            }
            """);
        var (_, body, _) = await host.PostAsync("/environment/validate", env);
        Assert.Empty(Strings(body!["errors"]));
        Assert.Contains(Strings(body["warnings"]), w => w.Contains("'m2'"));
    }

    [Fact]
    public async Task Put_of_an_invalid_environment_is_400_with_errors_and_leaves_the_file_alone()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        string before = File.ReadAllText(host.ConfigFile);
        JsonObject env = (JsonObject)(await host.GetAsync("/environment")).Body!;
        env["Profiles"]!["default"]!["Provider"] = "Nope";
        var (status, body, _) = await host.PutAsync("/environment", env);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.NotEmpty(Strings(body!["errors"]));
        Assert.Equal(before, File.ReadAllText(host.ConfigFile));
    }

    [Fact]
    public async Task Models_of_an_unsaved_provider_use_the_form_values_and_expand_references()
    {
        Environment.SetEnvironmentVariable("LLM_TEST_LISTKEY", "from-the-environment");
        try
        {
            await using TestHostKit host = await TestHostKit.StartAsync(options: o =>
            {
                o.ModelListTimeout = TimeSpan.FromSeconds(7);
                o.ExpandableVariables.Add("LLM_TEST_LISTKEY");
            });
            var (status, body, _) = await host.PostAsync("/providers/models", Obj("""
                { "name": "Draft", "provider": { "ServiceType": "fake-key", "BaseUrl": "http://draft.test", "ApiKey": "${LLM_TEST_LISTKEY}",
                  "Inference": { "MaxTokens": 10, "Options": { "x": "y" } } } }
                """));
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal("api", (string)body!["source"]!);
            JsonArray models = (JsonArray)body["models"]!;
            Assert.Equal("m-small", (string)models[0]!["name"]!);
            Assert.Equal("Small", (string)models[0]!["displayName"]!);
            Assert.Equal(8000, (int)models[0]!["contextWindow"]!);
            Assert.Equal(1.5m, (decimal)models[0]!["inputPricePerMillion"]!);
            Assert.Null(models[1]!["displayName"]);

            var request = host.Key.LastRequest!;
            Assert.Equal("Draft", request.ProviderName);
            Assert.Equal("http://draft.test", request.BaseUrl);
            Assert.Equal("from-the-environment", request.ApiKey);
            Assert.Equal(TimeSpan.FromSeconds(7), request.Timeout);
            Assert.Equal(10, (int)request.Options!["MaxTokens"]!);
            Assert.Equal("y", (string)request.Options["x"]!);
            Assert.DoesNotContain("from-the-environment", body.ToJsonString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("LLM_TEST_LISTKEY", null);
        }
    }

    [Fact]
    public async Task A_masked_key_in_the_models_request_uses_the_stored_key_of_that_provider()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        var (status, _, _) = await host.PostAsync("/providers/models", Obj("""
            { "name": "main", "provider": { "ServiceType": "fake-key", "BaseUrl": "http://main.test", "ApiKey": "********" } }
            """));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("sk-real-main", host.Key.LastRequest!.ApiKey);

        // No stored provider of that name: no key at all, never the mask.
        await host.PostAsync("/providers/models", Obj("""
            { "name": "unsaved", "provider": { "ServiceType": "fake-key", "BaseUrl": "http://x", "ApiKey": "********" } }
            """));
        Assert.Null(host.Key.LastRequest!.ApiKey);
    }

    [Fact]
    public async Task Model_listing_failures_are_400_with_the_code_of_the_exception()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();

        var unauthorized = await host.PostAsync("/providers/models", Obj("""
            { "name": "x", "provider": { "ServiceType": "fake-key", "BaseUrl": "http://unauthorized.test", "ApiKey": "k" } }
            """));
        Assert.Equal(HttpStatusCode.BadRequest, unauthorized.Status);
        Assert.Equal("models_unauthorized", (string)unauthorized.Body!["code"]!);
        Assert.NotNull(unauthorized.Body["error"]);

        var unsupported = await host.PostAsync("/providers/models", Obj("""{ "name": "x", "provider": { "ServiceType": "fake-cli" } }"""));
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.Status);
        Assert.Equal("models_not_supported", (string)unsupported.Body!["code"]!);

        var unknown = await host.PostAsync("/providers/models", Obj("""{ "name": "x", "provider": { "ServiceType": "nope" } }"""));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.Status);
        Assert.Equal("models_bad_config", (string)unknown.Body!["code"]!);

        var malformed = await host.PostAsync("/providers/models", Obj("""{ "name": "x" }"""));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.Status);
        Assert.NotNull(malformed.Body!["code"]);
    }

    [Fact]
    public async Task Templates_can_be_listed_read_written_and_deleted()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        Assert.Empty((JsonArray)(await host.GetAsync("/templates")).Body!);

        var put = await host.PutAsync("/templates/analyst_system", Obj("""{ "text": "You are an analyst. Ñandú." }"""));
        Assert.Equal(HttpStatusCode.OK, put.Status);
        Assert.Equal("analyst_system", (string)put.Body!["name"]!);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount("You are an analyst. Ñandú."), (long)put.Body["size"]!);
        Assert.True(File.Exists(Path.Combine(host.TemplatesDir, "analyst_system.md")));

        var list = (JsonArray)(await host.GetAsync("/templates")).Body!;
        Assert.Equal("analyst_system", (string)list.Single()!["name"]!);
        Assert.Equal((long)put.Body["size"]!, (long)list.Single()!["size"]!);

        var get = await host.GetAsync("/templates/analyst_system");
        Assert.Equal("You are an analyst. Ñandú.", (string)get.Body!["text"]!);

        Assert.Equal(HttpStatusCode.NoContent, (await host.SendAsync(HttpMethod.Delete, "/templates/analyst_system")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/templates/analyst_system")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await host.SendAsync(HttpMethod.Delete, "/templates/analyst_system")).Status);
    }

    [Theory]
    [InlineData("a..b")]
    [InlineData("..%2fsecret")]
    [InlineData("..%5csecret")]
    [InlineData("%2e%2e%2f%2e%2e%2fsecret")]
    [InlineData("bad%20name")]
    [InlineData("C%3A%5Cwindows%5Cwin.ini")]
    public async Task Template_names_that_could_leave_the_folder_are_rejected_and_nothing_outside_is_touched(string name)
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        string outside = Path.Combine(host.Dir, "secret.md");
        await File.WriteAllTextAsync(outside, "TOP SECRET");

        foreach (HttpMethod method in new[] { HttpMethod.Get, HttpMethod.Put, HttpMethod.Delete })
        {
            var result = await host.SendAsync(method, "/templates/" + name, method == HttpMethod.Put ? """{ "text": "overwritten" }""" : null);
            Assert.NotEqual(HttpStatusCode.OK, result.Status);
            Assert.NotEqual(HttpStatusCode.NoContent, result.Status);
            Assert.DoesNotContain("TOP SECRET", result.Body?.ToJsonString() ?? string.Empty);
        }

        Assert.Equal("TOP SECRET", await File.ReadAllTextAsync(outside));
    }

    [Fact]
    public async Task A_name_of_81_characters_is_rejected_and_one_of_80_is_accepted()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PutAsync("/templates/" + new string('a', 81), Obj("""{ "text": "x" }"""))).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.PutAsync("/templates/" + new string('a', 80), Obj("""{ "text": "x" }"""))).Status);
    }

    [Fact]
    public async Task A_custom_prefix_and_group_conventions_are_honoured()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        var response = await host.Client.GetAsync("/api/llm-config/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/elsewhere/")).StatusCode);
    }

    [Fact]
    public async Task A_masked_key_is_not_sent_to_another_url_or_service()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        var url = await host.PostAsync("/providers/models", Obj("""
            { "name": "Main", "provider": { "ServiceType": "fake-key", "BaseUrl": "http://attacker.test", "ApiKey": "********" } }
            """));
        Assert.Equal(HttpStatusCode.BadRequest, url.Status);
        Assert.Equal("models_no_key", (string)url.Body!["code"]!);
        Assert.Null(host.Key.LastRequest);

        var service = await host.PostAsync("/providers/models", Obj("""
            { "name": "Main", "provider": { "ServiceType": "fake-generic", "BaseUrl": "http://main.test", "ApiKey": "********" } }
            """));
        Assert.Equal("models_no_key", (string)service.Body!["code"]!);
        Assert.Null(host.Key.LastRequest);

        // The unchanged target still works, a trailing slash included.
        var same = await host.PostAsync("/providers/models", Obj("""
            { "name": "Main", "provider": { "ServiceType": "fake-key", "BaseUrl": "http://main.test/", "ApiKey": "********" } }
            """));
        Assert.Equal(HttpStatusCode.OK, same.Status);
        Assert.Equal("sk-real-main", host.Key.LastRequest!.ApiKey);
    }

    [Fact]
    public async Task Models_expand_a_variable_only_when_it_is_the_stored_value_or_allow_listed()
    {
        Environment.SetEnvironmentVariable("LLM_TEST_KEY", "key-from-env");
        Environment.SetEnvironmentVariable("LLM_TEST_PRIVATE", "private-value");
        try
        {
            await using TestHostKit host = await TestHostKit.StartAsync();

            // Identical to the stored value of the same provider: expanded.
            await host.PostAsync("/providers/models", Obj("""
                { "name": "FromEnv", "provider": { "ServiceType": "fake-key", "BaseUrl": "http://env.test", "ApiKey": "${LLM_TEST_KEY}" } }
                """));
            Assert.Equal("key-from-env", host.Key.LastRequest!.ApiKey);

            // Any other reference stays literal, in every field, and a missing variable is not turned into "".
            await host.PostAsync("/providers/models", Obj("""
                { "name": "FromEnv", "provider": { "ServiceType": "fake-key", "BaseUrl": "http://x.test/${LLM_TEST_PRIVATE}",
                  "ApiKey": "${LLM_TEST_PRIVATE}-${LLM_TEST_MISSING}", "ApiVersion": "${LLM_TEST_PRIVATE}" } }
                """));
            var request = host.Key.LastRequest!;
            Assert.Equal("http://x.test/${LLM_TEST_PRIVATE}", request.BaseUrl);
            Assert.Equal("${LLM_TEST_PRIVATE}-${LLM_TEST_MISSING}", request.ApiKey);
            Assert.Equal("${LLM_TEST_PRIVATE}", request.ApiVersion);

            // A name that is not a word ("a-b") is never a reference.
            await host.PostAsync("/providers/models", Obj("""
                { "name": "Draft", "provider": { "ServiceType": "fake-key", "BaseUrl": "http://d.test", "ApiKey": "${LLM-TEST-KEY}" } }
                """));
            Assert.Equal("${LLM-TEST-KEY}", host.Key.LastRequest!.ApiKey);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LLM_TEST_KEY", null);
            Environment.SetEnvironmentVariable("LLM_TEST_PRIVATE", null);
        }
    }

    [Fact]
    public async Task A_masked_secret_does_not_move_to_another_provider_or_service()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        string before = File.ReadAllText(host.ConfigFile);

        // The role now points at another provider: its masked token must not be taken from the old one.
        JsonObject env = (JsonObject)(await host.GetAsync("/environment")).Body!;
        ((JsonObject)env["Providers"]!)["Cli2"] = Obj("""{ "ServiceType": "fake-cli", "Inference": { "Options": { "Effort": "low", "Token": "tok-two" } } }""");
        env["Profiles"]!["cli"]!["Provider"] = "Cli2";
        var role = await host.PutAsync("/environment", env);
        Assert.Equal(HttpStatusCode.BadRequest, role.Status);
        Assert.Contains(Strings(role.Body!["errors"]), e => e.Contains("Profiles.cli", StringComparison.Ordinal) && e.Contains("provider changed", StringComparison.Ordinal));

        // The provider changes its service: the masked ApiKey is not carried over.
        env = (JsonObject)(await host.GetAsync("/environment")).Body!;
        env["Providers"]!["Main"]!["ServiceType"] = "fake-generic";
        var service = await host.PutAsync("/environment", env);
        Assert.Equal(HttpStatusCode.BadRequest, service.Status);
        Assert.Contains(Strings(service.Body!["errors"]), e => e.Contains("Providers.Main", StringComparison.Ordinal) && e.Contains("service type", StringComparison.Ordinal));

        Assert.Equal(before, File.ReadAllText(host.ConfigFile));
    }

    private sealed class MemoryStore(JsonObject? section) : ILlmEnvironmentStore
    {
        public JsonObject? Section { get; private set; } = section;

        public Task<JsonObject?> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult((JsonObject?)Section?.DeepClone());

        public Task WriteAsync(JsonObject value, CancellationToken cancellationToken = default)
        {
            Section = (JsonObject)value.DeepClone();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Every_key_that_matches_ignoring_case_is_masked_and_restored()
    {
        // A JSON configuration file cannot hold both spellings, so the section comes from a store of the host.
        MemoryStore store = new(Obj("""
            { "Providers": { "Main": { "ServiceType": "fake-key", "BaseUrl": "http://main.test", "ApiKey": "sk-one", "apiKey": "sk-two" } },
              "Profiles": { "default": { "Provider": "Main", "Model": "m-small" } } }
            """));
        await using TestHostKit host = await TestHostKit.StartAsync(services: s => s.AddSingleton<ILlmEnvironmentStore>(store));
        JsonObject env = (JsonObject)(await host.GetAsync("/environment")).Body!;
        Assert.Equal("********", (string)env["Providers"]!["Main"]!["ApiKey"]!);
        Assert.Equal("********", (string)env["Providers"]!["Main"]!["apiKey"]!);
        Assert.DoesNotContain("sk-", env.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, (await host.PutAsync("/environment", env)).Status);
        Assert.Equal("sk-one", (string)store.Section!["Providers"]!["Main"]!["ApiKey"]!);
        Assert.Equal("sk-two", (string)store.Section["Providers"]!["Main"]!["apiKey"]!);
    }

    [Fact]
    public async Task An_empty_DefaultProfile_is_a_validation_error()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        JsonObject env = (JsonObject)(await host.GetAsync("/environment")).Body!;
        env["DefaultProfile"] = "";

        var validate = await host.PostAsync("/environment/validate", env);
        Assert.Contains(Strings(validate.Body!["errors"]), e => e.Contains("DefaultProfile is empty", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PutAsync("/environment", env)).Status);

        env.Remove("DefaultProfile");
        Assert.Equal(HttpStatusCode.OK, (await host.PutAsync("/environment", env)).Status);
    }

    [Fact]
    public async Task The_etag_travels_in_the_body_of_get_and_put_and_is_never_saved()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        var get = await host.GetAsync("/environment");
        string etag = TestHostKit.EtagOf(get.Response);
        Assert.Equal(etag, (string)get.Body!["etag"]!);

        // The client sends the body back as it got it: the reserved key is dropped, not stored.
        var put = await host.PutAsync("/environment", get.Body!, etag);
        Assert.Equal(HttpStatusCode.OK, put.Status);
        Assert.Equal(TestHostKit.EtagOf(put.Response), (string)put.Body!["etag"]!);
        Assert.Null(put.Body["environment"]!["etag"]);
        Assert.False(host.StoredSection().ContainsKey("etag"));

        // The next GET carries the etag of what was saved.
        var again = await host.GetAsync("/environment");
        Assert.Equal((string)put.Body["etag"]!, (string)again.Body!["etag"]!);
    }

    private const string Legacy = """
        {
          "AITaskAgent": {
            "LlmProviders": {
              "Providers": {
                "Main": { "ServiceType": "fake-key", "BaseUrl": "http://main.test", "ApiKey": "sk-real-main" },
                "Cli": { "ServiceType": "fake-cli", "Inference": { "Options": { "Token": "tok-real", "Effort": "high" } } }
              },
              "Roles": {
                "default": { "Provider": "Main", "Model": "m-small" },
                "cli": { "Provider": "Cli", "Model": "c1", "Inference": { "Options": { "Token": "role-tok" } } }
              },
              "DefaultRole": "default",
              "RoleDefaults": { "Inference": { "Options": { "Token": "defaults-tok" } } }
            }
          }
        }
        """;

    [Fact]
    public async Task A_file_with_the_former_keys_is_shown_with_the_new_ones_and_its_secrets_survive_a_save_that_migrates_it()
    {
        await using TestHostKit host = await TestHostKit.StartAsync(initial: Legacy);
        JsonObject env = (JsonObject)(await host.GetAsync("/environment")).Body!;
        Assert.Null(env["Roles"]);
        Assert.Null(env["DefaultRole"]);
        Assert.Null(env["RoleDefaults"]);
        Assert.Equal("default", (string)env["DefaultProfile"]!);
        Assert.Equal("********", (string)env["Profiles"]!["cli"]!["Inference"]!["Options"]!["Token"]!);
        Assert.Equal("********", (string)env["ProfileDefaults"]!["Inference"]!["Options"]!["Token"]!);

        // The client sends Profiles with masks; the file on disk still says Roles: the stored values are restored.
        var (status, body, _) = await host.PutAsync("/environment", env);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("********", (string)body!["environment"]!["Profiles"]!["cli"]!["Inference"]!["Options"]!["Token"]!);

        JsonObject stored = host.StoredSection();
        Assert.Null(stored["Roles"]);
        Assert.Null(stored["DefaultRole"]);
        Assert.Null(stored["RoleDefaults"]);
        Assert.Equal("default", (string)stored["DefaultProfile"]!);
        Assert.Equal("role-tok", (string)stored["Profiles"]!["cli"]!["Inference"]!["Options"]!["Token"]!);
        Assert.Equal("defaults-tok", (string)stored["ProfileDefaults"]!["Inference"]!["Options"]!["Token"]!);
        Assert.Equal("sk-real-main", (string)stored["Providers"]!["Main"]!["ApiKey"]!);
    }

    [Fact]
    public async Task A_body_with_the_former_keys_is_migrated_before_it_is_validated_and_saved()
    {
        await using TestHostKit host = await TestHostKit.StartAsync();
        JsonObject env = (JsonObject)(await host.GetAsync("/environment")).Body!;
        JsonNode profiles = env["Profiles"]!;
        env.Remove("Profiles");
        env["Roles"] = profiles;
        env.Remove("DefaultProfile");
        env["DefaultRole"] = "default";

        var validate = await host.PostAsync("/environment/validate", env.DeepClone());
        Assert.Empty((JsonArray)validate.Body!["errors"]!);

        Assert.Equal(HttpStatusCode.OK, (await host.PutAsync("/environment", env)).Status);
        JsonObject stored = host.StoredSection();
        Assert.Null(stored["Roles"]);
        Assert.Equal("role-tok", (string)stored["Profiles"]!["cli"]!["Inference"]!["Options"]!["Token"]!);
        Assert.Equal("default", (string)stored["DefaultProfile"]!);
    }
}
