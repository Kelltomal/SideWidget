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
            api.resume();
        } else if (api.playTrackById(id) !== true) {
            return "not-ready";
        }

        for (let attempt = 0; attempt < 32; attempt++) {
            await delay(250);
            if (confirmed()) return "playing";
        }
        return "not-confirmed";
    }

    async function run() {
        while (true) {
            let pause = 500;
            try {
                const response = await fetch(endpoint + "/next", {
                    headers, cache: "no-store", credentials: "omit", redirect: "error",
                    signal: AbortSignal.timeout(3000)
                });
                if (response.status === 200) {
                    const { requestId, trackId } = await response.json();
                    if (typeof requestId === "string" && /^[a-f0-9]{32}$/.test(requestId) && validTrack(trackId)) {
                        let outcome = "not-confirmed";
                        try { outcome = await play(trackId); } catch {}
                        await fetch(endpoint + "/result", {
                            method: "POST",
                            headers: { ...headers, "Content-Type": "application/json" },
                            credentials: "omit", redirect: "error",
                            signal: AbortSignal.timeout(3000),
                            body: JSON.stringify({ requestId, outcome })
                        });
                    }
                } else if (response.status !== 204) {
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
