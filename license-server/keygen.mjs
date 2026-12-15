// Creates the signing key pair and the admin key once (secrets/), never overwriting existing ones.
import { webcrypto as crypto } from "node:crypto";
import fs from "node:fs";
if (fs.existsSync("secrets/signing-key.json")) { console.log("Anahtarlar zaten var."); process.exit(0); }
const pair = await crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
const jwk = await crypto.subtle.exportKey("jwk", pair.privateKey);
const spki = Buffer.from(await crypto.subtle.exportKey("spki", pair.publicKey)).toString("base64");
const admin = Buffer.from(crypto.getRandomValues(new Uint8Array(24))).toString("base64url");
fs.mkdirSync("secrets", { recursive: true });
fs.writeFileSync("secrets/signing-key.json", JSON.stringify(jwk));
fs.writeFileSync("secrets/public-key.txt", spki);
fs.writeFileSync("secrets/admin-token.txt", admin);
console.log("Anahtarlar olusturuldu.");
