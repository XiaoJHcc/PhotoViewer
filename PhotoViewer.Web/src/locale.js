import { setLocalePreference } from "./strings.g.js";

const params = new URLSearchParams(globalThis.location?.search ?? "");
let storedLanguage = null;
try {
    const settings = JSON.parse(globalThis.localStorage?.getItem("PhotoViewer.Settings") ?? "null");
    storedLanguage = settings?.language ?? null;
} catch {
    storedLanguage = null;
}

const locale = setLocalePreference(params.get("lang") ?? storedLanguage ?? "system");
if (globalThis.document?.documentElement) globalThis.document.documentElement.lang = locale;
