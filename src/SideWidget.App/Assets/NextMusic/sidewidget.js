(() => {
    "use strict";

    if (location.origin !== "https://music.yandex.ru") return;
    const marker = Symbol.for("sidewidget.nextmusic.v1");
    if (window[marker]) return;
    window[marker] = true;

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
        let waiting = 0;
        while (true) {
            const api = window.nextmusicApi;
            if (!api?.playTrackById || !api.getCurrentTrack || !api.getState) {
                waiting = 0;
                await delay(250);
                continue;
            }
            // An empty player can accept a track before it has a queue snapshot.
            let ready = false, hasPlayer = false;
            try {
                ready = !api.getQueueSnapshot || !!api.getQueueSnapshot();
                hasPlayer = !!api.getState();
            } catch { /* The queue may still be initializing. */ }
            if (ready) waiting = 0;
            // Do not claim a cold-start request just because the JS API exists.
            // A live but empty player needs less time than a still-missing player.
            else if (++waiting < (hasPlayer ? 20 : 60)) {
                await delay(250);
                continue;
            }
            let pause = 500;
            try {
                const response = await fetch(endpoint + "/next", {
                    headers, cache: "no-store", credentials: "omit", redirect: "error",
                    signal: AbortSignal.timeout(3000)
                });
                if (response.status === 200) {
                    const { requestId, trackId, observe } = await response.json();
                    if (observe === true) {
                        try { await reportPlaying(api, true); } catch { /* Player is changing. */ }
                    } else if (typeof requestId === "string" && /^[a-f0-9]{32}$/.test(requestId) && validTrack(trackId)) {
                        let outcome = "not-confirmed";
                        try { outcome = await Promise.race([play(trackId), delay(10000).then(() => "not-confirmed")]); }
                        catch { /* Report the unresolved request and keep accepting new tracks. */ }
                        await report(requestId, outcome);
                    }
                } else if (response.status === 204) {
                    try { await reportPlaying(api); } catch { /* Retry metadata on the next idle poll. */ }
                } else {
                    pause = 3000;
                }
            } catch {
                pause = 3000;
            }
            await delay(pause);
        }
    }

    void run();
})();
