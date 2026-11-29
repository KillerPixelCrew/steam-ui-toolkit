/**
 * Exposes unique source-fingerprint resolution when Steam supplies Webpack factories.
 * @param scope Diagnostic chunk-label suffix for this resolver capture.
 * @returns The client format and checked lookup helpers. ESM only supports format detection.
 * @throws When the runtime is absent, a fingerprint is invalid or a requested match/load fails.
 */
function createSteamUiModuleResolver(scope) {
    // Nothing is read while Steam's UI is still starting. A document Steam has just replaced (opening
    // Big Picture from the desktop) carries the webpack runtime before its chunks have loaded, so a
    // probe then counted no module and stood as incompatible for the whole generation, and requiring
    // modules ahead of Steam's own initialization left its UI stuck before login. Steam's app reports
    // its services initialized at the end of its after-login init; older clients only report the
    // stages before it.
    const app = window.App;
    const started = !app
        ? false
        : typeof app.GetServicesInitialized === "function"
          ? app.GetServicesInitialized() === true
          : typeof app.BFinishedInitBeforeLogin === "function"
            ? app.BFinishedInitBeforeLogin() === true
            : typeof app.BFinishedInitStageOne === "function"
              ? app.BFinishedInitStageOne() === true
              : true;
    if (!started) throw new Error("Steam modules unavailable: Steam is still starting");
    let runtime;
    const chunks = window.webpackChunksteamui;
    if (!chunks && typeof document !== "undefined"
        && Array.from(document.scripts ?? []).some((script) =>
            script.type === "module" && /\/library\.js\?contenthash=[\w-]+$/u.test(script.src))) {
        const modules = Reflect.get(window, Symbol.for("SteamUiToolkit.esmBindings.v1"));
        if (Array.isArray(modules)) {
            const matches = (tokens) => {
                if (!Array.isArray(tokens) || tokens.length === 0 ||
                    !tokens.every(token => typeof token === "string" && token.length > 0)) {
                    throw new Error("Steam module fingerprint invalid");
                }
                const contains = (entry) => tokens.every(token => entry.tokens.includes(token));
                const exact = modules.map((module, index) => ({module, index}))
                    .filter(({module}) => module.tokens.length === tokens.length && contains(module));
                return exact.length ? exact : modules.map((module, index) => ({module, index}))
                    .filter(({module}) => contains(module));
            };
            const resolve = (id) => {
                if (!/^esm:\d+$/u.test(id) || !modules[Number(id.slice(4))]) {
                    throw new Error(`Steam ESM binding group absent: ${id}`);
                }
                return modules[Number(id.slice(4))].exports;
            };
            const findUnique = (tokens) => {
                const match = matches(tokens);
                return match.length === 1 ? [`esm:${match[0].index}`, match[0].module.source] : null;
            };
            const resolveTokens = (tokens) => {
                const found = findUnique(tokens);
                if (!found) throw new Error(`Steam ESM binding group absent or ambiguous: ${tokens.join(", ")}`);
                return resolve(found[0]);
            };
            return Object.assign(resolve, {
                format: "esm",
                hasEsmBindings: true,
                count: (tokens) => matches(tokens).length,
                findUnique,
                resolve: resolveTokens,
                exported: (tokens, predicate) => {
                    const values = new Set();
                    for (const value of Object.values(resolveTokens(tokens) ?? {})) {
                        try { if (predicate(value)) values.add(value); } catch { }
                    }
                    if (values.size !== 1) throw new Error(`Steam ESM export absent or ambiguous: ${tokens.join(", ")}`);
                    return [...values][0];
                },
                storageProvider: () => {
                    const found = findUnique(["GetDefaultTransport", "m_transport"]);
                    const accessor = found ? resolve(found[0]).storageTransport : null;
                    return { transportModule: found ? 1 : 0, provider: typeof accessor === "function" ? 1 : 0,
                        accessor: typeof accessor === "function" ? accessor : null };
                },
            });
        }
        // The initialized ESM document can still host gates using Steam's public objects.
        const unsupported = () => {
            throw new Error("This Steam ESM client does not expose Webpack module factories.");
        };
        return Object.assign(unsupported, {
            format: "esm",
            count: unsupported,
            findUnique: unsupported,
            resolve: unsupported,
            exported: unsupported,
            storageProvider: unsupported,
        });
    }
    const capture = [
        [`steam_ui_${scope}_${Date.now()}`],
        {},
        (value) => {
            runtime = value;
        },
    ];
    chunks?.push(capture);
    // Webpack's push runs the callback at once and then keeps the entry in the array for good. The
    // callback is a closure of the evaluated script, so the entry pinned that whole script: every
    // probe, and every replaced bridge with its 2.2 MB source and the state of all its gates. The
    // runtime never reads an entry again after it has run, so ours is taken back out.
    try {
        const index = Array.prototype.lastIndexOf.call(chunks ?? [], capture);
        if (index >= 0) Array.prototype.splice.call(chunks, index, 1);
    } catch {
        // An array that refuses the splice keeps the entry, as before.
    }
    if (!runtime?.m) throw new Error("Steam modules unavailable");
    // Standalone probes and the bridge inspect the same runtime. Repeating every fingerprint's
    // text search in each probe stalls Steam's UI thread during a synchronization pass.
    const cacheKey = Symbol.for("SteamUiToolkit.moduleResolverCache.v1");
    let caches = Reflect.get(window, cacheKey);
    if (!caches) {
        caches = new WeakMap();
        Object.defineProperty(window, cacheKey, {value: caches, configurable: true});
    }
    let cache = caches.get(runtime);
    if (!cache) {
        cache = {sources: new WeakMap(), ids: [], factories: [], matches: new Map()};
        caches.set(runtime, cache);
    }
    // A factory's source is stable by function identity, including across separate evaluations.
    const sources = cache.sources;
    const sourceOf = (factory) => {
        let source = sources.get(factory);
        if (source === undefined) {
            source = Function.prototype.toString.call(factory);
            sources.set(factory, source);
        }
        return source;
    };
    // No memory of a failure. Steam's loader records a module before running its factory and never
    // re-runs one that threw, so a later call returns whatever exports that factory set, the object
    // Steam's own code now uses, and the shape tests below accept or refuse it. Remembering the
    // failure made a module that threw once during a cold start unusable for the bridge's life.
    const requirePresent = (id) => {
        if (typeof id !== "string" || typeof runtime.m[id] !== "function")
            throw new Error(`Steam module absent: ${id}`);
        try {
            return runtime(id);
        } catch (error) {
            throw new Error(`Steam module resolution failed: ${id}: ${String(error)}`);
        }
    };
    const matches = (tokens) => {
        if (
            !Array.isArray(tokens) ||
            tokens.length < 1 ||
            !tokens.every((token) => typeof token === "string" && token.length > 0)
        )
            throw new Error("Steam module fingerprint invalid");
        // Steam registers chunks after startup and can replace a factory without changing the
        // module count. Check every id and factory before trusting a cached unique match.
        const ids = Object.keys(runtime.m);
        if (
            ids.length !== cache.ids.length ||
            !ids.every((id, index) => id === cache.ids[index] && runtime.m[id] === cache.factories[index])
        ) {
            cache.ids = ids;
            cache.factories = ids.map((id) => runtime.m[id]);
            cache.matches.clear();
        }
        const key = JSON.stringify(tokens);
        const remembered = cache.matches.get(key);
        if (remembered) return remembered;
        const found = ids.filter((id) => {
            const factory = runtime.m[id];
            if (typeof factory !== "function") return false;
            const source = sourceOf(factory);
            return tokens.every((token) => source.includes(token));
        });
        cache.matches.set(key, found);
        return found;
    };
    /** Counts matching factories without executing them; invalid tokens throw. */
    requirePresent.count = (tokens) => matches(tokens).length;
    /** Returns the unique factory id/source pair, or null on absence or ambiguity. */
    requirePresent.findUnique = (tokens) => {
        const ids = matches(tokens);
        return ids.length === 1 ? [ids[0], sourceOf(runtime.m[ids[0]])] : null;
    };
    /** Loads one uniquely matched module; invalid, absent, ambiguous or failed loads throw. */
    requirePresent.resolve = (tokens) => {
        const ids = matches(tokens);
        if (ids.length !== 1)
            throw new Error(
                `Steam module ${ids.length ? "ambiguous" : "absent"}: ${tokens.join(", ")}`,
            );
        return requirePresent(ids[0]);
    };
    /**
     * Selects one distinct export of a uniquely fingerprinted module.
     * @param tokens Nonempty source tokens that must all match one factory.
     * @param predicate Shape predicate; throwing getters and predicates are ignored.
     * @returns The unique matching value; aliases count once. Absence or ambiguity throws.
     */
    requirePresent.exported = (tokens, predicate) => {
        if (typeof predicate !== "function") throw new Error("Steam export predicate invalid");
        const exports = requirePresent.resolve(tokens);
        const fits = new Set();
        for (const name of Object.keys(exports ?? {})) {
            try {
                const value = exports[name];
                if (predicate(value)) fits.add(value);
            } catch {
                // An export whose getter or shape test throws is not the one being looked for.
            }
        }
        if (fits.size !== 1)
            throw new Error(
                `Steam export ${fits.size ? "ambiguous" : "absent"}: ${tokens.join(", ")}`,
            );
        return [...fits][0];
    };
    // Storage's installed transport module exports a zero-argument function whose entire body
    // returns its closed-over singleton. It has no author tokens of its own. Keep this strict
    // structural selection here so the standalone probe and the gate inspect the same shape.
    // Only the already uniquely fingerprinted module is loaded; no provider accessor is called.
    requirePresent.storageProvider = () => {
        const ids = matches(["GetDefaultTransport", "m_transport"]);
        if (ids.length !== 1) return { transportModule: ids.length, provider: 0, accessor: null };
        const exports = requirePresent(ids[0]);
        const fits = new Set();
        const accessorSource =
            /^function\s+[A-Za-z_$][\w$]*\s*\(\s*\)\s*\{\s*return[ \t]+[A-Za-z_$][\w$]*\s*;?\s*\}$/;
        const bindingSource = /^\(\s*\)\s*=>\s*[A-Za-z_$][\w$]*\s*$/;
        for (const descriptor of Object.values(Object.getOwnPropertyDescriptors(exports ?? {}))) {
            let value;
            if (Object.prototype.hasOwnProperty.call(descriptor, "value")) {
                value = descriptor.value;
            } else {
                // Webpack's export bindings are getters. Read only the evidenced pure identifier
                // return, never a getter that calls something or performs other work.
                if (
                    typeof descriptor.get !== "function" ||
                    !bindingSource.test(sourceOf(descriptor.get))
                )
                    continue;
                value = Reflect.apply(descriptor.get, exports, []);
            }
            if (typeof value === "function" && accessorSource.test(sourceOf(value)))
                fits.add(value);
        }
        return {
            transportModule: ids.length,
            provider: fits.size,
            accessor: fits.size === 1 ? [...fits][0] : null,
        };
    };
    return Object.assign(requirePresent, { format: "webpack" });
}

// @steam-ui-module-resolver-end
