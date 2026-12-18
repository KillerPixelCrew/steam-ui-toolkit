using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SteamUiToolkit;

/// <summary>Resolves only source-identified bindings from already loaded Steam ESM chunks.</summary>
internal static class SteamUiEsmBindings
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    private const string RegistryKey = "SteamUiToolkit.esmBindings.v1";

    /// <param name="connection">The SharedJSContext connection.</param>
    /// <param name="sourcePlan">
    ///     One binding plan, or <c>{"plans":[...]}</c> with one plan per supported Steam build. The plan whose
    ///     exact entry script the document loaded is used; Stable and Beta can run different builds.
    /// </param>
    /// <param name="token">Cancels the preparation.</param>
    internal static async Task PrepareAsync(SteamUiCdpConnection connection, string sourcePlan,
        CancellationToken token)
    {
        using var planSet = JsonDocument.Parse(sourcePlan);
        var staging = "steam-ui-esm-" + Guid.NewGuid().ToString("N");
        var source = $$"""
            (async()=> {
              const set=JSON.parse({{SteamCef.JsString(sourcePlan)}});
              const plans=Array.isArray(set.plans)?set.plans:[set];
              const staged={{SteamCef.JsString(staging)}};
              if (location.origin!=="https://steamloopback.host" || window.webpackChunksteamui ||
                  window.App?.GetServicesInitialized?.()!==true)
                return null;
              const entries=Array.from(document.scripts).filter(s=>s.type==="module" &&
                /\/library\.js\?contenthash=[\w-]+$/u.test(s.src)).map(s=>s.src);
              if (!entries.length) return null;
              const selected=plans.findIndex(p=>entries.includes(new URL(p.entry,location.origin).href));
              if (selected<0) return JSON.stringify({plan:-1,entry:new URL(entries[0]).pathname+new URL(entries[0]).search});
              const plan=plans[selected];
              const nameAt=(src,range)=>{
                const name=src.slice(range[0],range[0]+range[1]);
                if(!/^[A-Za-z_$][\w$]*$/u.test(name)) throw Error("Invalid Steam ESM binding range");
                return name;
              };
              const anchors=[];
              const names=[];
              const stage={anchors};
              Object.defineProperty(window,staged,{value:stage,configurable:true});
              for(const chunk of plan.chunks){
                if(!/^\/(?:chunk~[a-f0-9]+|library)\.js\?contenthash=[\w-]+$/u.test(chunk.url))
                  throw Error("Invalid Steam ESM chunk URL");
                const url=new URL(chunk.url,location.origin).href;
                if(!performance.getEntriesByName(url,"resource").length){
                  anchors.push(null);names.push(null);continue;
                }
                const reply=await fetch(url,{cache:"force-cache"});
                if(!reply.ok) throw Error("Steam ESM chunk could not be read");
                const bytes=await reply.arrayBuffer();
                const digest=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes)),
                  x=>x.toString(16).padStart(2,"0")).join("");
                if(digest!==chunk.sha256) throw Error("Steam ESM chunk hash changed");
                const src=new TextDecoder("utf-8",{ignoreBOM:true}).decode(bytes);
                const module=await import(url);
                const owner=module[nameAt(src,chunk.anchor)];
                if(typeof owner!=="function") throw Error("Steam ESM anchor export changed shape");
                anchors.push(owner);
                // A binding names a module-scope identifier, or a class-name string literal the
                // build emitted inline, which the verified hash above pins to this source.
                names.push(chunk.bindings.map(binding=>{
                  const text=src.slice(binding.range[0],binding.range[0]+binding.range[1]);
                  return /^(`|")[\w-]+\1$/u.test(text)?{literal:text.slice(1,-1)}:nameAt(src,binding.range);
                }));
              }
              return window[staged]===stage ? JSON.stringify({plan:selected,names}) : null;
            })()
            """;

        try
        {
            var (value, error) = await connection.EvaluateAsync(source, Budget, token).ConfigureAwait(false);
            if (error is not null)
            {
                throw new IOException(SteamUiShared.Bound(error, SteamUiShared.MaximumDiagnosticLength));
            }

            if (value is null || value == "null")
            {
                return;
            }

            using var reply = JsonDocument.Parse(value);
            var selected = reply.RootElement.GetProperty("plan").GetInt32();
            if (selected < 0)
            {
                var entry = reply.RootElement.GetProperty("entry").GetString() ?? string.Empty;
                SteamUiLog.Change("steam.ui.esm.bindings",
                    "No Steam ESM binding plan matches this client's entry "
                    + SteamUiShared.Bound(entry, SteamUiShared.MaximumDiagnosticLength)
                    + "; module-dependent Steam UI patches stay unavailable.");
                return;
            }

            var plan = planSet.RootElement.TryGetProperty("plans", out var plans)
                ? plans[selected]
                : planSet.RootElement;
            var names = reply.RootElement.GetProperty("names");
            var references = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var chunks = plan.GetProperty("chunks");
            for (var index = 0; index < chunks.GetArrayLength(); index++)
            {
                if (names[index].ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                var response = await connection.InvokeAsync("Runtime.evaluate", writer =>
                {
                    writer.WriteString("expression",
                        $"window[{SteamCef.JsString(staging)}]?.anchors[{index}]");
                    writer.WriteString("objectGroup", staging);
                    writer.WriteBoolean("returnByValue", false);
                }, Budget, token).ConfigureAwait(false);
                var owner = ObjectId(response.GetProperty("result"));
                if (owner is null)
                {
                    continue;
                }

                var scope = await FindScopeAsync(connection, owner, token).ConfigureAwait(false);
                if (scope is null)
                {
                    continue;
                }

                var bindings = chunks[index].GetProperty("bindings");
                var values = await ReadBindingsAsync(connection, owner, scope, names[index], staging, token)
                    .ConfigureAwait(false);
                for (var slot = 0; slot < bindings.GetArrayLength(); slot++)
                {
                    var member = ReadMember(values, slot.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (member is { } found && (ObjectId(found) is not null || found.TryGetProperty("value", out _)))
                    {
                        references.Add(bindings[slot].GetProperty("key").GetString()!, found);
                    }
                }
            }

            await PublishAsync(connection, plan.GetProperty("groups"), references, staging, token)
                .ConfigureAwait(false);
            SteamUiLog.Change("steam.ui.esm.bindings",
                $"Prepared {references.Count} Steam ESM binding(s) from verified loaded chunks.");
        }
        finally
        {
            try
            {
                await connection.EvaluateAsync($"delete window[{SteamCef.JsString(staging)}]", TimeSpan.FromSeconds(1),
                    CancellationToken.None).ConfigureAwait(false);
                await connection.InvokeAsync("Runtime.releaseObjectGroup",
                    writer => writer.WriteString("objectGroup", staging), TimeSpan.FromSeconds(1),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // A replaced target releases its own references.
            }
        }
    }

    private static string? ObjectId(JsonElement value)
    {
        return value.TryGetProperty("objectId", out var objectId) ? objectId.GetString() : null;
    }

    private static Task<JsonElement> InspectAsync(SteamUiCdpConnection connection, string objectId,
        CancellationToken token)
    {
        return connection.InvokeAsync("Runtime.getProperties", writer =>
        {
            writer.WriteString("objectId", objectId);
            writer.WriteBoolean("ownProperties", true);
            writer.WriteBoolean("generatePreview", false);
        }, Budget, token);
    }

    private static JsonElement? ReadMember(JsonElement members, string name)
    {
        foreach (var member in members.EnumerateArray())
        {
            if (member.GetProperty("name").GetString() == name && member.TryGetProperty("value", out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static async Task<string?> FindScopeAsync(SteamUiCdpConnection connection, string owner,
        CancellationToken token)
    {
        var properties = await InspectAsync(connection, owner, token).ConfigureAwait(false);
        if (!properties.TryGetProperty("internalProperties", out var internals)
            || ReadMember(internals, "[[Scopes]]") is not { } scopeList
            || ObjectId(scopeList) is not { } scopeListId)
        {
            return null;
        }

        var scopes = await InspectAsync(connection, scopeListId, token).ConfigureAwait(false);
        foreach (var entry in scopes.GetProperty("result").EnumerateArray())
        {
            if (entry.TryGetProperty("value", out var scope)
                && scope.TryGetProperty("description", out var description) && description.GetString() == "Module"
                && ObjectId(scope) is { } scopeId)
            {
                return scopeId;
            }
        }

        return null;
    }

    private static async Task<JsonElement> ReadBindingsAsync(SteamUiCdpConnection connection, string owner, string scope,
        JsonElement selectedNames, string staging, CancellationToken token)
    {
        var reply = await connection.InvokeAsync("Runtime.callFunctionOn", writer =>
        {
            writer.WriteString("objectId", owner);
            // Returning the module scope itself would enumerate thousands of unrelated values.
            writer.WriteString("functionDeclaration",
                "function(scope,names){return names.map(name=>typeof name===\"string\"?scope.object?.[name]:name?.literal);}");
            writer.WriteString("objectGroup", staging);
            writer.WriteBoolean("returnByValue", false);
            writer.WriteStartArray("arguments");
            writer.WriteStartObject();
            writer.WriteString("objectId", scope);
            writer.WriteEndObject();
            writer.WriteStartObject();
            writer.WritePropertyName("value");
            selectedNames.WriteTo(writer);
            writer.WriteEndObject();
            writer.WriteEndArray();
        }, Budget, token).ConfigureAwait(false);
        if (reply.TryGetProperty("exceptionDetails", out _)
            || ObjectId(reply.GetProperty("result")) is not { } result)
        {
            throw new IOException("Selected Steam ESM scope bindings are not readable.");
        }

        var values = await InspectAsync(connection, result, token).ConfigureAwait(false);
        return values.GetProperty("result");
    }

    private static async Task PublishAsync(SteamUiCdpConnection connection, JsonElement groups,
        Dictionary<string, JsonElement> references, string staging, CancellationToken token)
    {
        var keys = references.Keys.ToArray();
        var locate = await connection.InvokeAsync("Runtime.evaluate", writer =>
        {
            writer.WriteString("expression", $"window[{SteamCef.JsString(staging)}]");
            writer.WriteString("objectGroup", staging);
        }, Budget, token).ConfigureAwait(false);
        if (ObjectId(locate.GetProperty("result")) is not { } anchor)
        {
            return;
        }

        var result = await connection.InvokeAsync("Runtime.callFunctionOn", writer =>
        {
            writer.WriteString("objectId", anchor);
            writer.WriteString("functionDeclaration",
                $$"""
                  function(staging,groups,keys,...values){
                    if(window[staging]!==this)return false;
                    const bindings=new Map(keys.map((key,i)=>[key,values[i]]));
                    const direct=(key)=>{
                      const value=bindings.get(key);
                      const method=key==="jsx"?"jsx":key==="react"?"useMemo":null;
                      const original=method&&value?.default;
                      return original&&typeof value[method]==="function" && original[method]===value[method]
                        ? original : value;
                    };
                    const modules=groups.filter(g=>g.keys.every(k=>bindings.has(k))).map(g=>({
                      tokens:g.tokens,
                      source:g.signature??g.tokens.join(" "),
                      exports:g.direct?direct(g.keys[0]):Object.fromEntries(g.keys.map(k=>[k,bindings.get(k)]))
                    }));
                    Object.defineProperty(window,Symbol.for("{{RegistryKey}}"),{value:modules,configurable:true});
                    return true;
                  }
                  """);
            writer.WriteBoolean("returnByValue", true);
            writer.WriteStartArray("arguments");
            writer.WriteStartObject();
            writer.WriteString("value", staging);
            writer.WriteEndObject();
            writer.WriteStartObject();
            writer.WritePropertyName("value");
            groups.WriteTo(writer);
            writer.WriteEndObject();
            writer.WriteStartObject();
            writer.WritePropertyName("value");
            JsonSerializer.Serialize(writer, keys);
            writer.WriteEndObject();
            foreach (var key in keys)
            {
                writer.WriteStartObject();
                var remote = references[key];
                if (ObjectId(remote) is { } remoteId)
                {
                    writer.WriteString("objectId", remoteId);
                }
                else
                {
                    writer.WritePropertyName("value");
                    remote.GetProperty("value").WriteTo(writer);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }, Budget, token).ConfigureAwait(false);
        if (result.TryGetProperty("exceptionDetails", out _)
            || result.GetProperty("result").GetProperty("value").ValueKind != JsonValueKind.True)
        {
            throw new IOException("The Steam ESM bindings could not be published in the current document.");
        }
    }
}
