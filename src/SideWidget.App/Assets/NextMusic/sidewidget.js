(() => {
    "use strict";

    if (location.origin !== "https://music.yandex.ru") return;
    const marker = Symbol.for("sidewidget.nextmusic.v1");
    if (window[marker]) return;
    // The optional installation check can read the last response without
    // issuing another /next request, which could consume a queued command.
    let state = "starting";
    window[marker] = Object.freeze({ get state() { return state; } });

    const endpoint = "http://127.0.0.1:47832";
    const headers = { "X-SideWidget-Next-Music": "__SIDEWIDGET_KEY__" };
    const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
    const validTrack = id => typeof id === "string" && /^[0-9]{1,20}$/.test(id);

    async function play(id) {
        const api = window.nextmusicApi;
        if (!api?.playTrackById || !api?.getCurrentTrack || !api?.getState) return "not-ready";
        const matches = () => {
            const track = api.getCurrentTrack();
            return String(track?.id) === id || String(track?.realId) === id;
        };
        const confirmed = () => matches() && api.getState()?.status === "playing";
        if (confirmed()) return "playing";
        if (matches() && api.getState()?.status === "paused" && api.resume) {
            await api.resume();
        } else if (await api.playTrackById(id) !== true) {
            return "not-ready";
        }

        if (confirmed()) return "playing";
        for (let attempt = 0; attempt < 32; attempt++) {
            await delay(250);
            if (confirmed()) return "playing";
        }
        return "not-confirmed";
    }

    async function report(requestId, outcome) {
        // Only the receipt can be retried. Never submit the track to the player twice.
        const body = JSON.stringify({ requestId, outcome });
        for (let attempt = 0; attempt < 2; attempt++) {
            try {
                const response = await fetch(endpoint + "/result", {
                    method: "POST",
                    headers: { ...headers, "Content-Type": "application/json" },
                    credentials: "omit", redirect: "error", body,
                    signal: AbortSignal.timeout(3000)
                });
                if (response.status < 500) return;
            } catch { /* The host may have received the receipt already. */ }
            if (!attempt) await delay(250);
        }
    }

    let lastPlaying = "";
    async function reportPlaying(api, observe = false) {
        const state = api.getState();
        const playing = state?.status === "playing";
        if (!playing && !observe) return;
        const track = api.getCurrentTrack();
        const trackId = [track?.id, track?.realId].map(String).find(validTrack);
        const title = typeof track?.title === "string" ? track.title.trim().slice(0, 240) : "";
        if (!trackId || !title) return;
        const artist = (Array.isArray(track.artists) ? track.artists.map(a =>
            typeof a === "string" ? a : a?.name).filter(Boolean).join(", ") : "").slice(0, 240);
        const metadata = { trackId, title, artist };
        const key = JSON.stringify(metadata);
        if (!observe && key === lastPlaying) return;
        // Only the queue requests a clock, and only while Windows has none.
        const body = observe ? JSON.stringify({
            ...metadata, playing, stopped: state?.status === "stopped" || state?.status === "ended",
            position: state?.progress?.position ?? api.getAudioTime?.() ?? null,
            duration: typeof track.durationMs === "number" ? track.durationMs / 1000 : null,
            rate: state?.speed ?? 1
        }) : key;
        const response = await fetch(endpoint + "/playing", {
            method: "POST", headers: { ...headers, "Content-Type": "application/json" },
            credentials: "omit", redirect: "error", body, signal: AbortSignal.timeout(1500)
        });
        if (playing && (response.status === 204 || response.status === 404)) lastPlaying = key;
    }

    async function run() {
        // Leave the request on the host while the page and its player are starting.
        // The host checks authorization again when the add-on takes the request.
        let waitingSince = null, initialized, retry = 500;
        while (true) {
            const api = window.nextmusicApi;
            if (!api?.playTrackById || !api.getCurrentTrack || !api.getState) {
                state = "api-unavailable";
                waitingSince = null;
                initialized = undefined;
                await delay(250);
                continue;
            }
            // An empty player can accept a track before it has a queue snapshot.
            let ready = initialized === api, hasPlayer = false;
            if (!ready) try {
                ready = !api.getQueueSnapshot || !!api.getQueueSnapshot();
                hasPlayer = !!api.getState();
            } catch { /* The queue may still be initializing. */ }
            if (ready) waitingSince = null;
            // Do not claim a cold-start request just because the JS API exists.
            // A live but empty player needs less time than a still-missing player.
            else {
                // In the tray, 60 nominal 250 ms ticks can take a full minute.
                waitingSince ??= Date.now();
                if (Date.now() - waitingSince < (hasPlayer ? 250 : 15000)) {
                    state = "starting";
                    await delay(250);
                    continue;
                }
            }
            initialized = api;
            let pause = 500;
            try {
                const response = await fetch(endpoint + "/next", {
                    headers: { ...headers, Accept: "application/vnd.sidewidget.next-v2+json" }, cache: "no-store", credentials: "omit", redirect: "error",
                    signal: AbortSignal.timeout(6500)
                });
                retry = 500;
                if (response.status === 200) {
                    const { requestId, trackId, observe, command, idle, fast } = await response.json();
                    state = "connected";
                    if (idle === true) {
                        try { await reportPlaying(api); } catch { /* Retry on next heartbeat. */ }
                        continue;
                    }
                    if (observe === true) {
                        try { await reportPlaying(api, true); } catch { /* Player is changing. */ }
                        if (fast) continue;
                    } else if (typeof requestId === "string" && /^[a-f0-9]{32}$/.test(requestId) && (validTrack(trackId) || command)) {
                        let outcome = "not-confirmed";
                        try {
                            if (command) {
                                const method = new Map([["play", "resume"], ["pause", "pause"],
                                    ["next", "next"], ["previous", "prev"]]).get(command);
                                if (method && typeof api[method] === "function") {
                                    const accepted = Promise.resolve(api[method]()).then(value =>
                                        value === false ? "not-confirmed" : "accepted");
                                    outcome = await Promise.race([accepted, delay(2500).then(() => "not-confirmed")]);
                                }
                            } else {
                                outcome = await Promise.race([play(trackId), delay(10000).then(() => "not-confirmed")]);
                            }
                        }
                        catch { /* Report the unresolved request and keep accepting new tracks. */ }
                        await report(requestId, outcome);
                        if (fast) continue;
                    }
                } else if (response.status === 204) {
                    state = "connected";
                    try { await reportPlaying(api); } catch { /* Retry metadata on the next idle poll. */ }
                } else {
                    state = response.status === 403 ? "rejected" : "http-error";
                    pause = 3000;
                }
            } catch {
                state = "unreachable";
                pause = retry;
                retry = Math.min(8000, retry * 2);
            }
            await delay(pause);
        }
    }

    void run();
})();
