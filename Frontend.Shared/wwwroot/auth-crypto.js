// Клиентский PBKDF2-SHA256 pre-hash (версия 1) через встроенный WebCrypto.
// Если браузер открыт в небезопасном контексте (HTTP по LAN IP), возвращает null — C# использует .NET fallback.
const DOMAIN_PREFIX = new TextEncoder().encode("FunAndChecks:v1:");
const ITERATIONS = 100000;
const KEY_BITS = 256;

function fromBase64(base64) {
    const bin = atob(base64);
    const bytes = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
    return bytes;
}

function toBase64(buffer) {
    const bytes = new Uint8Array(buffer);
    let bin = "";
    for (let i = 0; i < bytes.length; i++) bin += String.fromCharCode(bytes[i]);
    return btoa(bin);
}

export async function deriveVerifier(password, saltBase64) {
    if (!globalThis.crypto?.subtle) return null;
    const enc = new TextEncoder();
    const saltBytes = fromBase64(saltBase64);
    const fullSalt = new Uint8Array(DOMAIN_PREFIX.length + saltBytes.length);
    fullSalt.set(DOMAIN_PREFIX, 0);
    fullSalt.set(saltBytes, DOMAIN_PREFIX.length);

    const key = await crypto.subtle.importKey("raw", enc.encode(password), "PBKDF2", false, ["deriveBits"]);
    const bits = await crypto.subtle.deriveBits(
        { name: "PBKDF2", hash: "SHA-256", salt: fullSalt, iterations: ITERATIONS },
        key,
        KEY_BITS
    );
    return toBase64(bits);
}
