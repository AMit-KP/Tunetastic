/**
 * Tunetastic Community Localization Staging Worker v2
 * Handles:
 * 1. Zero-Login 48-Hour Sliding Draft Sessions (/api/draft, /api/drafts/resume)
 * 2. Multi-Version Community Proposals (Max 10) with Exact-Match Guard (/api/submit, /api/suggest)
 * 3. Collapsible Issue #143 Tracker Notifications
 * 4. Admin Review Queue & Approval (/api/pending, /api/approve)
 * 5. Automated Pull Request Creation via GitHub REST API (/api/sync-pr)
 * 6. Safe Post-Merge KV Cleanup (/api/cleanup-synced)
 */

const ALLOWED_ORIGINS = new Set([
  "https://amit-kp.github.io",
  "https://tunetastic.pages.dev"
]);

function getCorsHeaders(request) {
  const origin = request.headers.get("Origin");
  let allowOrigin = "https://amit-kp.github.io"; // Default strict fallback
  if (origin) {
    if (ALLOWED_ORIGINS.has(origin)) {
      allowOrigin = origin;
    } else if (/^http:\/\/(localhost|127\.0\.0\.1)(:\d+)?$/.test(origin)) {
      allowOrigin = origin;
    }
  }
  return {
    "Access-Control-Allow-Origin": allowOrigin,
    "Access-Control-Allow-Methods": "GET, POST, OPTIONS",
    "Access-Control-Allow-Headers": "Content-Type, Authorization, X-Session-ID",
    "Vary": "Origin"
  };
}

function jsonResponse(data, status = 200, corsHeaders = {}) {
  return new Response(JSON.stringify(data), {
    status,
    headers: {
      ...corsHeaders,
      "Content-Type": "application/json",
      "X-Content-Type-Options": "nosniff",
      "X-Frame-Options": "DENY",
      "Referrer-Policy": "strict-origin-when-cross-origin",
      "Strict-Transport-Security": "max-age=31536000; includeSubDomains"
    }
  });
}

function timingSafeEqualStrings(a, b) {
  const encoder = new TextEncoder();
  const aBytes = encoder.encode(a);
  const bBytes = encoder.encode(b);

  if (typeof crypto !== "undefined" && typeof crypto.timingSafeEqual === "function") {
    if (aBytes.byteLength !== bBytes.byteLength) return false;
    return crypto.timingSafeEqual(aBytes, bBytes);
  }

  // Constant-time comparison via bitwise XOR accumulator
  let diff = aBytes.length ^ bBytes.length;
  const maxLen = Math.max(aBytes.length, bBytes.length);
  for (let i = 0; i < maxLen; i++) {
    const aByte = i < aBytes.length ? aBytes[i] : 0;
    const bByte = i < bBytes.length ? bBytes[i] : 0;
    diff |= aByte ^ bByte;
  }
  return diff === 0;
}

async function verifyAdminAuth(request, env) {
  if (!env.ADMIN_PASSWORD_HASH || typeof env.ADMIN_PASSWORD_HASH !== "string" || env.ADMIN_PASSWORD_HASH.trim().length === 0) {
    return false;
  }
  const auth = request.headers.get("Authorization") || "";
  if (!auth.startsWith("Bearer ")) {
    return false;
  }
  const token = auth.slice(7).trim();
  if (!token) return false;

  const expected = env.ADMIN_PASSWORD_HASH.trim();

  // Mode 1: Direct constant-time match (if secret in Cloudflare is plaintext)
  if (timingSafeEqualStrings(token, expected)) {
    return true;
  }

  // Mode 2: SHA-256 digest constant-time match (if secret in Cloudflare is SHA-256 hex)
  try {
    const tokenHashBuf = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(token));
    const tokenHashHex = Array.from(new Uint8Array(tokenHashBuf)).map(b => b.toString(16).padStart(2, "0")).join("");
    if (timingSafeEqualStrings(tokenHashHex.toLowerCase(), expected.toLowerCase())) {
      return true;
    }
  } catch {}

  return false;
}


function formatToIST(date = new Date()) {
  try {
    const formatted = new Intl.DateTimeFormat("en-GB", {
      timeZone: "Asia/Kolkata",
      weekday: "short",
      day: "2-digit",
      month: "short",
      year: "numeric",
      hour: "2-digit",
      minute: "2-digit",
      second: "2-digit",
      hour12: true
    }).format(date);
    return formatted + " IST";
  } catch {
    const istOffset = 5.5 * 60 * 60 * 1000;
    return new Date(date.getTime() + istOffset).toUTCString().replace("GMT", "IST");
  }
}

const KNOWN_LANG_NAMES = {
  "hi-IN": "Hindi",
  "es-ES": "Spanish",
  "de-DE": "German",
  "fr-FR": "French",
  "ja-JP": "Japanese",
  "ru-RU": "Russian",
  "pt-BR": "Portuguese",
  "it-IT": "Italian",
  "zh-CN": "Chinese",
  "ar-SA": "Arabic"
};

function getLanguageLabel(code) {
  if (!code) return "";
  if (KNOWN_LANG_NAMES[code]) return `${KNOWN_LANG_NAMES[code]} (${code})`;
  try {
    const dn = new Intl.DisplayNames(["en"], { type: "language" });
    const name = dn.of(code.split("-")[0]);
    if (name) return `${name} (${code})`;
  } catch {}
  return code;
}

function getSessionId(request) {
  const sid = request.headers.get("X-Session-ID") || "";
  return sid.replace(/[^a-zA-Z0-9_\-]/g, "").slice(0, 64) || "anon";
}

function normalizeContributorName(raw) {
  const clean = String(raw || "")
    .replace(/^@+/, "")
    .replace(/[\r\n`|]/g, "")
    .trim();
  if (!clean) return "";
  const lower = clean.toLowerCase();
  return (lower === "unknown" || lower === "anonymous") ? "Anonymous" : clean;
}

function contributorDedupeKey(name) {
  return String(name || "").toLowerCase().replace(/@/g, "");
}

function upsertContributor(targetMap, displayList, rawName) {
  const clean = normalizeContributorName(rawName);
  if (!clean) return false;
  const key = contributorDedupeKey(clean);
  if (!targetMap.has(key)) {
    targetMap.set(key, displayList.length);
    displayList.push(clean);
    return true;
  }
  const idx = targetMap.get(key);
  const existing = displayList[idx];
  if (!existing.includes("@") && clean.includes("@")) {
    displayList[idx] = clean;
    return true;
  }
  return false;
}

function collectContributorsFromMap(map, targetMap, displayList) {
  if (!map || typeof map !== "object") return;
  for (const obj of Object.values(map)) {
    if (!obj || typeof obj !== "object") continue;
    const candidates = [];
    if (Array.isArray(obj.contributors)) {
      candidates.push(...obj.contributors);
    }
    if (obj.contributor) {
      String(obj.contributor).split(",").forEach(part => candidates.push(part));
    }
    if (candidates.length === 0) {
      candidates.push("Anonymous");
    }
    let addedAny = false;
    for (const c of candidates) {
      const clean = normalizeContributorName(c);
      if (!clean) continue;
      addedAny = true;
      upsertContributor(targetMap, displayList, clean);
    }
    if (!addedAny) {
      upsertContributor(targetMap, displayList, "Anonymous");
    }
  }
}

async function getLanguageContributors(env, language) {
  if (!language) return [];
  const raw = await env.SUBMISSIONS.get(`contributors:${language}`);
  if (!raw) return [];
  try {
    const parsed = JSON.parse(raw);
    return Array.isArray(parsed) ? parsed.map(normalizeContributorName).filter(Boolean) : [];
  } catch {
    return [];
  }
}

async function recordLanguageContributors(env, language, names) {
  if (!language || !Array.isArray(names) || names.length === 0) return;
  const cleaned = names.map(raw => normalizeContributorName(raw) || "Anonymous");
  if (cleaned.length === 0) return;

  const kvKey = `contributors:${language}`;
  const raw = await env.SUBMISSIONS.get(kvKey);
  let existing = [];
  try {
    if (raw) {
      const parsed = JSON.parse(raw);
      if (Array.isArray(parsed)) existing = parsed;
    }
  } catch {}

  const seenMap = new Map();
  existing.forEach((n, idx) => seenMap.set(contributorDedupeKey(n), idx));
  let changed = false;
  for (const name of cleaned) {
    if (upsertContributor(seenMap, existing, name)) {
      changed = true;
    }
  }
  if (changed) {
    await env.SUBMISSIONS.put(kvKey, JSON.stringify(existing));
  }
}

function setLockSession(currentLocks, k, sId, time) {
  if (!currentLocks[k] || typeof currentLocks[k] !== 'object') {
    currentLocks[k] = { sessions: {} };
  }
  if (!currentLocks[k].sessions || typeof currentLocks[k].sessions !== 'object') {
    const existingSId = currentLocks[k].sessionId;
    const existingTime = currentLocks[k].updatedAt || time;
    currentLocks[k].sessions = {};
    if (existingSId) {
      currentLocks[k].sessions[existingSId] = existingTime;
    }
  }
  currentLocks[k].sessions[sId] = time;
  currentLocks[k].sessionId = sId;
  currentLocks[k].updatedAt = time;
}

function removeLockSession(currentLocks, k, sId) {
  if (!currentLocks[k]) return;
  if (currentLocks[k].sessions && typeof currentLocks[k].sessions === 'object') {
    delete currentLocks[k].sessions[sId];
    const remaining = Object.entries(currentLocks[k].sessions);
    if (remaining.length === 0) {
      delete currentLocks[k];
    } else {
      currentLocks[k].sessionId = remaining[remaining.length - 1][0];
      currentLocks[k].updatedAt = remaining[remaining.length - 1][1];
    }
  } else if (currentLocks[k].sessionId === sId) {
    delete currentLocks[k];
  }
}

function escapeXmlAttribute(str) {
  return String(str || "")
    .replace(/&/g, "&amp;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&apos;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;");
}

function escapeXmlText(str) {
  return String(str || "")
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;");
}

function escapeRegex(str) {
  return String(str).replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

// XML Resw helper to merge translations into existing resw content safely
function mergeReswXml(existingXml, newTranslations) {
  let xml = existingXml;
  for (const [key, val] of Object.entries(newTranslations)) {
    const escapedVal = escapeXmlText(val);
    const safeKeyRegex = escapeRegex(key);
    const safeKeyAttr = escapeXmlAttribute(key);

    const regex = new RegExp(`(<data\\s+name="${safeKeyRegex}"[\\s\\S]*?<value>)[\\s\\S]*?(<\\/value>)`, 'g');
    if (regex.test(xml)) {
      // Function replacer prevents JavaScript special replacement patterns ($1, $&, $', etc.)
      xml = xml.replace(regex, (match, p1, p2) => `${p1}${escapedVal}${p2}`);
    } else {
      // Append before </root>
      const entry = `  <data name="${safeKeyAttr}" xml:space="preserve">\n    <value>${escapedVal}</value>\n  </data>\n</root>`;
      xml = xml.replace(/<\/root>\s*$/, entry);
    }
  }
  return xml;
}


async function syncPrStatuses(env, owner, repo) {
  if (!env.GITHUB_TOKEN) return;
  try {
    const candidateLangs = new Set(["hi-IN", "es-ES", "de-DE", "fr-FR", "ja-JP", "ru-RU", "pt-BR", "it-IT", "zh-CN", "ar-SA"]);
    try {
      const indexedLangsRaw = await env.SUBMISSIONS.get("approved_languages");
      if (indexedLangsRaw) JSON.parse(indexedLangsRaw).forEach(l => candidateLangs.add(l));
    } catch {}
    try {
      const list = await env.SUBMISSIONS.list({ prefix: "approved:" });
      if (list && list.keys) list.keys.forEach(item => candidateLangs.add(item.name.replace("approved:", "")));
    } catch {}

    const prCache = new Map();
    for (const lang of candidateLangs) {
      const approvedKey = `approved:${lang}`;
      const raw = await env.SUBMISSIONS.get(approvedKey);
      if (!raw) continue;
      let approvedMap = JSON.parse(raw);
      let changed = false;
      const mergedKeys = {};

      for (const [key, obj] of Object.entries(approvedMap)) {
        if (!obj.prNumber) continue;

        let prInfo = prCache.get(obj.prNumber);
        if (!prInfo) {
          try {
            const res = await fetch(`https://api.github.com/repos/${owner}/${repo}/pulls/${obj.prNumber}`, {
              headers: {
                "Authorization": `Bearer ${env.GITHUB_TOKEN}`,
                "User-Agent": "Tunetastic-L10n-Bot"
              }
            });
            if (res.ok) {
              const data = await res.json();
              prInfo = {
                state: data.state, // "open" or "closed"
                merged_at: data.merged_at, // string ISO or null
                html_url: data.html_url
              };
              prCache.set(obj.prNumber, prInfo);
            }
          } catch (e) {
            console.warn(`Could not check PR #${obj.prNumber}:`, e);
          }
        }

        if (prInfo) {
          if (prInfo.state === "closed" && prInfo.merged_at) {
            // PR IS MERGED (DONE!)
            mergedKeys[key] = {
              value: obj.value,
              translation: obj.translation || obj.value,
              contributor: obj.contributor,
              contributors: obj.contributors || (obj.contributor ? String(obj.contributor).split(",").map(s => s.trim()) : []),
              mergedAt: prInfo.merged_at,
              prNumber: obj.prNumber
            };
            delete approvedMap[key];
            changed = true;
          } else if (prInfo.state === "closed" && !prInfo.merged_at) {
            // PR IS CLOSED WITHOUT MERGE!
            delete obj.prNumber;
            delete obj.prUrl;
            delete obj.prBranch;
            delete obj.prState;
            delete obj.syncedAt;
            changed = true;
          } else if (prInfo.state === "open") {
            if (obj.prState !== "open") {
              obj.prState = "open";
              changed = true;
            }
          }
        }
      }

      if (Object.keys(mergedKeys).length > 0) {
        const mergedKey = `merged:${lang}`;
        const existingMergedRaw = await env.SUBMISSIONS.get(mergedKey);
        const existingMerged = existingMergedRaw ? JSON.parse(existingMergedRaw) : {};
        Object.assign(existingMerged, mergedKeys);
        await env.SUBMISSIONS.put(mergedKey, JSON.stringify(existingMerged));
      }

      if (changed) {
        if (Object.keys(approvedMap).length === 0) {
          await env.SUBMISSIONS.delete(approvedKey);
        } else {
          await env.SUBMISSIONS.put(approvedKey, JSON.stringify(approvedMap));
        }
      }
    }
  } catch (err) {
    console.warn("syncPrStatuses error:", err);
  }
}

export default {
  async fetch(request, env, ctx) {
    const corsHeaders = getCorsHeaders(request);

    if (request.method === "OPTIONS") {
      return new Response(null, { headers: corsHeaders });
    }

    const url = new URL(request.url);
    const path = url.pathname;
    const sessionId = getSessionId(request);

    try {
      // -----------------------------------------------------------------------
      // 1. DRAFT AUTOSAVE & 48-HOUR SLIDING WINDOW (Supports single & batch drafts)
      // -----------------------------------------------------------------------
      if (path === "/api/draft" && request.method === "POST") {
        const contentLength = parseInt(request.headers.get("content-length") || "0", 10);
        if (contentLength > 64 * 1024) {
          return jsonResponse({ error: "Draft payload exceeds 64KB limit" }, 413, corsHeaders);
        }

        const body = await request.json().catch(() => ({}));
        const { language, key, text, drafts, updatedAt } = body;
        if (!language || typeof language !== "string" || !/^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,4})?$/.test(language)) {
          return jsonResponse({ error: "Valid language locale required" }, 400, corsHeaders);
        }
        if (!key && !drafts) {
          return jsonResponse({ error: "Language and either key or drafts required" }, 400, corsHeaders);
        }
        if (key && typeof text === "string" && text.length > 4000) {
          return jsonResponse({ error: "Draft text exceeds 4000 character limit" }, 400, corsHeaders);
        }

        const draftKey = `draft:${language}:${sessionId}`;
        const existingDraftRaw = await env.SUBMISSIONS.get(draftKey);
        const draftData = existingDraftRaw ? JSON.parse(existingDraftRaw) : { keys: {}, updatedAt: null };

        // Update active locks map
        const lockMapKey = `active_locks:${language}`;
        const currentLocksRaw = await env.SUBMISSIONS.get(lockMapKey);
        const currentLocks = currentLocksRaw ? JSON.parse(currentLocksRaw) : {};

        if (drafts && typeof drafts === "object") {
          const draftEntries = Object.entries(drafts);
          if (draftEntries.length > 250) {
            return jsonResponse({ error: "Batch drafts exceed limit of 250 items" }, 400, corsHeaders);
          }
          const now = Date.now();
          for (const [dKey, dText] of draftEntries) {
            if (dText && typeof dText === "string" && dText.trim().length > 0) {
              if (dText.length <= 4000) {
                draftData.keys[dKey] = dText;
                setLockSession(currentLocks, dKey, sessionId, now);
              }
            } else {
              delete draftData.keys[dKey];
              removeLockSession(currentLocks, dKey, sessionId);
            }
          }
          draftData.updatedAt = updatedAt || new Date().toISOString();
        } else if (key) {
          if (text && typeof text === "string" && text.trim().length > 0) {
            draftData.keys[key] = text;
            draftData.updatedAt = new Date().toISOString();
            setLockSession(currentLocks, key, sessionId, Date.now());
          } else {
            delete draftData.keys[key];
            removeLockSession(currentLocks, key, sessionId);
          }
        }

        // 48-hour sliding TTL (172800 seconds)
        await env.SUBMISSIONS.put(draftKey, JSON.stringify(draftData), { expirationTtl: 172800 });
        await env.SUBMISSIONS.put(lockMapKey, JSON.stringify(currentLocks), { expirationTtl: 172800 });

        return jsonResponse({ success: true, ttl: 172800 }, 200, corsHeaders);
      }

      // Resume drafts for current session
      if (path === "/api/drafts/resume" && request.method === "GET") {
        const lang = url.searchParams.get("lang");
        if (!lang) return jsonResponse({ drafts: {} }, 200, corsHeaders);

        const draftKey = `draft:${lang}:${sessionId}`;
        const raw = await env.SUBMISSIONS.get(draftKey);
        if (!raw) return jsonResponse({ drafts: {} }, 200, corsHeaders);

        const data = JSON.parse(raw);
        return jsonResponse({ drafts: data.keys || {}, updatedAt: data.updatedAt || null }, 200, corsHeaders);
      }

      // Discard drafts for current session
      if (path === "/api/drafts/discard" && request.method === "POST") {
        const { language } = await request.json().catch(() => ({}));
        if (language) {
          const draftKey = `draft:${language}:${sessionId}`;
          await env.SUBMISSIONS.delete(draftKey);

          // Clear active locks for this session
          const lockMapKey = `active_locks:${language}`;
          const currentLocksRaw = await env.SUBMISSIONS.get(lockMapKey);
          if (currentLocksRaw) {
            const currentLocks = JSON.parse(currentLocksRaw);
            let modified = false;
            for (const k of Object.keys(currentLocks)) {
              removeLockSession(currentLocks, k, sessionId);
              modified = true;
            }
            if (modified) {
              await env.SUBMISSIONS.put(lockMapKey, JSON.stringify(currentLocks), { expirationTtl: 172800 });
            }
          }
        }
        return jsonResponse({ success: true }, 200, corsHeaders);
      }

      // Release active locks for session on tab close / unload (supports keepalive fetch, sendBeacon, and image ping)
      if (path === "/api/drafts/release-lock" && (request.method === "POST" || request.method === "GET")) {
        let body = {};
        if (request.method === "POST") {
          try {
            const rawText = await request.text();
            if (rawText) body = JSON.parse(rawText);
          } catch {}
        }
        const language = body.language || url.searchParams.get("lang");
        const rawSid = request.headers.get("X-Session-ID") || url.searchParams.get("sid") || url.searchParams.get("sessionId") || body.sessionId || "";
        const sid = rawSid.replace(/[^a-zA-Z0-9_\-]/g, "").slice(0, 64) || sessionId;

        if (language && sid && sid !== "anon" && /^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,4})?$/.test(language)) {
          const lockMapKey = `active_locks:${language}`;
          const currentLocksRaw = await env.SUBMISSIONS.get(lockMapKey);
          if (currentLocksRaw) {
            const currentLocks = JSON.parse(currentLocksRaw);
            let modified = false;
            for (const k of Object.keys(currentLocks)) {
              removeLockSession(currentLocks, k, sid);
              modified = true;
            }
            if (modified) {
              await env.SUBMISSIONS.put(lockMapKey, JSON.stringify(currentLocks), { expirationTtl: 172800 });
            }
          }
        }
        return jsonResponse({ success: true }, 200, corsHeaders);
      }

      // Reset/clear active locks for a language (admin reset or clearing orphaned locks)
      if (path === "/api/locks/clear" && request.method === "POST") {
        if (!(await verifyAdminAuth(request, env))) {
          return jsonResponse({ error: "Unauthorized" }, 401, corsHeaders);
        }
        const language = url.searchParams.get("lang");
        if (language && /^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,4})?$/.test(language)) {
          await env.SUBMISSIONS.delete(`active_locks:${language}`);
        }
        return jsonResponse({ success: true, message: `Active locks cleared for ${language}` }, 200, corsHeaders);
      }

      // Key-specific Proposals Stack (up to 10 versions)
      if (path === "/api/proposals" && request.method === "GET") {
        const lang = url.searchParams.get("lang");
        const key = url.searchParams.get("key");
        if (!lang || !key) return jsonResponse({ proposals: [] }, 200, corsHeaders);
        const proposalKey = `proposals:${lang}:${key}`;
        const raw = await env.SUBMISSIONS.get(proposalKey);
        const proposals = raw ? JSON.parse(raw) : [];
        return jsonResponse({ proposals }, 200, corsHeaders);
      }

      // Live status of locks, approved strings, and proposals for a language
      if (path === "/api/status" && request.method === "GET") {
        const lang = url.searchParams.get("lang");
        if (!lang) return jsonResponse({ locks: {}, approved: {}, proposals: {} }, 200, corsHeaders);

        // Active Locks
        const locksRaw = await env.SUBMISSIONS.get(`active_locks:${lang}`);
        const allLocks = locksRaw ? JSON.parse(locksRaw) : {};
        // Filter out expired locks older than 48 hours
        const activeLocks = {};
        const now = Date.now();
        for (const [k, lock] of Object.entries(allLocks)) {
          let hasMine = false;
          let hasOther = false;

          if (lock && lock.sessions && typeof lock.sessions === "object") {
            for (const [sId, sTime] of Object.entries(lock.sessions)) {
              if (now - sTime < 172800 * 1000) {
                if (sId === sessionId) hasMine = true;
                else hasOther = true;
              }
            }
          } else if (lock && lock.updatedAt && (now - lock.updatedAt < 172800 * 1000)) {
            if (lock.sessionId === sessionId) hasMine = true;
            else hasOther = true;
          }

          if (hasMine && hasOther) {
            activeLocks[k] = "both";
          } else if (hasMine) {
            activeLocks[k] = "mine";
          } else if (hasOther) {
            activeLocks[k] = "other";
          }
        }

        // Approved
        const approvedRaw = await env.SUBMISSIONS.get(`approved:${lang}`);
        const approved = approvedRaw ? JSON.parse(approvedRaw) : {};

        // Proposals summary (counts and preview) - guarded against KV list() daily quota exhaustion
        let proposalsSummary = {};
        try {
          const summaryRaw = await env.SUBMISSIONS.get(`proposals_summary:${lang}`);
          if (summaryRaw) {
            proposalsSummary = JSON.parse(summaryRaw);
          } else {
            try {
              const proposalsList = await env.SUBMISSIONS.list({ prefix: `proposals:${lang}:` });
              for (const item of proposalsList.keys) {
                const k = item.name.replace(`proposals:${lang}:`, "");
                const rawP = await env.SUBMISSIONS.get(item.name);
                if (rawP) {
                  const arr = JSON.parse(rawP);
                  proposalsSummary[k] = {
                    count: arr.length,
                    isFull: arr.length >= 10
                  };
                }
              }
            } catch (listErr) {
              // KV list() daily limit exceeded - gracefully fallback so /api/status NEVER fails
            }
          }
        } catch {}

        // Merged (PR merged into repository)
        const mergedRaw = await env.SUBMISSIONS.get(`merged:${lang}`);
        const merged = mergedRaw ? JSON.parse(mergedRaw) : {};

        // Persistent contributors list (includes submitted, dismissed, approved, and merged)
        const contributorsList = [];
        const contributorsSeen = new Map();
        try {
          const persisted = await getLanguageContributors(env, lang);
          for (const name of persisted) {
            upsertContributor(contributorsSeen, contributorsList, name);
          }
        } catch {}
        collectContributorsFromMap(approved, contributorsSeen, contributorsList);
        collectContributorsFromMap(merged, contributorsSeen, contributorsList);

        return jsonResponse({ locks: activeLocks, approved, merged, proposals: proposalsSummary, contributors: contributorsList }, 200, corsHeaders);
      }

      // Lightweight, edge-cached homepage summary (approved + merged keys only, ZERO KV list() calls)
      if (path === "/api/home-status" && request.method === "GET") {
        const rawLangs = (url.searchParams.get("langs") || "")
          .split(",")
          .map(s => s.trim())
          .filter(s => /^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,4})?$/.test(s));
        const langList = Array.from(new Set(rawLangs)).sort().slice(0, 50);

        if (langList.length === 0) {
          return jsonResponse({ statuses: {} }, 200, corsHeaders);
        }

        const cacheControl = "public, max-age=60";
        const cacheKey = new Request(`${url.origin}/api/home-status?langs=${encodeURIComponent(langList.join(","))}`, { method: "GET" });
        const cache = (typeof caches !== "undefined" && caches.default) ? caches.default : null;

        if (cache) {
          try {
            const cached = await cache.match(cacheKey);
            if (cached) {
              const cachedBody = await cached.text();
              return new Response(cachedBody, {
                status: 200,
                headers: {
                  ...corsHeaders,
                  "Content-Type": "application/json",
                  "Cache-Control": cacheControl,
                  "X-Content-Type-Options": "nosniff",
                  "X-Frame-Options": "DENY",
                  "Referrer-Policy": "strict-origin-when-cross-origin",
                  "Strict-Transport-Security": "max-age=31536000; includeSubDomains",
                  "X-Cache": "HIT"
                }
              });
            }
          } catch {}
        }

        const statuses = {};
        await Promise.all(
          langList.map(async (lang) => {
            try {
              const [approvedRaw, mergedRaw] = await Promise.all([
                env.SUBMISSIONS.get(`approved:${lang}`),
                env.SUBMISSIONS.get(`merged:${lang}`)
              ]);
              const approvedObj = approvedRaw ? JSON.parse(approvedRaw) : {};
              const mergedObj = mergedRaw ? JSON.parse(mergedRaw) : {};
              statuses[lang] = {
                approvedKeys: approvedObj && typeof approvedObj === "object" ? Object.keys(approvedObj) : [],
                mergedKeys: mergedObj && typeof mergedObj === "object" ? Object.keys(mergedObj) : []
              };
            } catch {
              statuses[lang] = { approvedKeys: [], mergedKeys: [] };
            }
          })
        );

        const bodyText = JSON.stringify({ statuses });

        if (cache) {
          const toCache = new Response(bodyText, {
            status: 200,
            headers: {
              "Content-Type": "application/json",
              "Cache-Control": cacheControl
            }
          });
          try {
            if (ctx && typeof ctx.waitUntil === "function") {
              ctx.waitUntil(cache.put(cacheKey, toCache));
            } else {
              await cache.put(cacheKey, toCache);
            }
          } catch {}
        }

        return new Response(bodyText, {
          status: 200,
          headers: {
            ...corsHeaders,
            "Content-Type": "application/json",
            "Cache-Control": cacheControl,
            "X-Content-Type-Options": "nosniff",
            "X-Frame-Options": "DENY",
            "Referrer-Policy": "strict-origin-when-cross-origin",
            "Strict-Transport-Security": "max-age=31536000; includeSubDomains",
            "X-Cache": "MISS"
          }
        });
      }

      // -----------------------------------------------------------------------
      // 2. PROPOSALS SUBMISSION & EXACT-MATCH GUARD (MAX 10 SLOTS)
      // -----------------------------------------------------------------------
      if (path === "/api/submit" && request.method === "POST") {
        const contentLength = parseInt(request.headers.get("content-length") || "0", 10);
        if (contentLength > 128 * 1024) {
          return jsonResponse({ error: "Payload exceeds 128KB limit" }, 413, corsHeaders);
        }

        const body = await request.json().catch(() => ({}));
        const { language, contributor = "Unknown", translations = {}, details = {} } = body;

        if (!language || typeof language !== "string" || !/^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,4})?$/.test(language)) {
          return jsonResponse({ error: "Valid language locale required" }, 400, corsHeaders);
        }

        const sanitizedContributor = String(contributor || "Unknown")
          .replace(/^@+/, "")
          .replace(/[\r\n`|]/g, "")
          .trim()
          .slice(0, 40) || "Unknown";

        const keys = Object.keys(translations);
        if (keys.length === 0) {
          return jsonResponse({ error: "Non-empty translations required" }, 400, corsHeaders);
        }
        if (keys.length > 150) {
          return jsonResponse({ error: "Submissions exceed maximum batch limit of 150 strings" }, 400, corsHeaders);
        }

        const accepted = [];
        const duplicates = [];
        const fullSlots = [];

        let approvedMap = {};
        try {
          const approvedRaw = await env.SUBMISSIONS.get(`approved:${language}`);
          if (approvedRaw) approvedMap = JSON.parse(approvedRaw);
        } catch {}

        for (const [k, text] of Object.entries(translations)) {
          if (typeof text !== "string" || text.length > 4000) {
            continue;
          }
          const proposalKey = `proposals:${language}:${k}`;
          const raw = await env.SUBMISSIONS.get(proposalKey);
          let proposals = raw ? JSON.parse(raw) : [];

          // 1. Max 10 slots check
          if (proposals.length >= 10) {
            fullSlots.push(k);
            continue;
          }

          // 2. Strict Exact Match Duplicate Guard (Preserving genuine whitespace)
          const isExactMatch = proposals.some(p => p.text === text);
          if (isExactMatch) {
            duplicates.push(k);
            continue;
          }

          // Add to proposals
          const newProposal = {
            id: `p_${Date.now()}_${crypto.randomUUID().slice(0, 8)}`,
            text,
            contributor: sanitizedContributor,
            sessionId,
            timestamp: new Date().toISOString()
          };
          proposals.push(newProposal);
          await env.SUBMISSIONS.put(proposalKey, JSON.stringify(proposals));
          const kSource = (details && details[k] && details[k].source) ? String(details[k].source).slice(0, 4000) : "";
          const kContext = (details && details[k] && details[k].context) ? String(details[k].context).slice(0, 500) : "";
          let kPrevTrans = (details && details[k] && details[k].previousTranslation) ? String(details[k].previousTranslation).slice(0, 4000) : "";
          let kPrevStatus = (details && details[k] && details[k].previousStatus) ? String(details[k].previousStatus).slice(0, 50) : "";
          if (!kPrevTrans && approvedMap[k] && (approvedMap[k].value || approvedMap[k].translation)) {
            kPrevTrans = approvedMap[k].value || approvedMap[k].translation;
            kPrevStatus = "Approved";
          }
          accepted.push({
            key: k,
            text,
            source: kSource,
            context: kContext,
            previousTranslation: kPrevTrans,
            previousStatus: kPrevStatus
          });
        }

        // Update proposals summary index & persist contributor credit
        if (accepted.length > 0) {
          try {
            const summaryKey = `proposals_summary:${language}`;
            const existingRaw = await env.SUBMISSIONS.get(summaryKey);
            const summary = existingRaw ? JSON.parse(existingRaw) : {};
            for (const a of accepted) {
              const pKey = `proposals:${language}:${a.key}`;
              const pRaw = await env.SUBMISSIONS.get(pKey);
              if (pRaw) {
                const arr = JSON.parse(pRaw);
                summary[a.key] = {
                  count: arr.length,
                  isFull: arr.length >= 10
                };
              }
            }
            await env.SUBMISSIONS.put(summaryKey, JSON.stringify(summary));
          } catch {}
          try {
            await recordLanguageContributors(env, language, [sanitizedContributor]);
          } catch {}
        }

        // Release locks for submitted keys for this session
        const lockMapKey = `active_locks:${language}`;
        const currentLocksRaw = await env.SUBMISSIONS.get(lockMapKey);
        if (currentLocksRaw) {
          const currentLocks = JSON.parse(currentLocksRaw);
          for (const k of keys) {
            removeLockSession(currentLocks, k, sessionId);
          }
          await env.SUBMISSIONS.put(lockMapKey, JSON.stringify(currentLocks), { expirationTtl: 172800 });
        }

        // Send Collapsed GitHub Tracker Comment to Issue #143
        if (env.GITHUB_TOKEN && env.TRACKER_ISSUE_NUMBER && accepted.length > 0) {
          try {
            const escapeCell = (val) => String(val || "")
              .replace(/\|/g, "\\|")
              .replace(/`/g, "\\`")
              .replace(/</g, "&lt;")
              .replace(/>/g, "&gt;")
              .replace(/\r?\n/g, " ")
              .trim() || "-";
            const tableRows = accepted.slice(0, 100).map(a => {
              let transCell = `\`${escapeCell(a.text)}\``;
              if (a.previousTranslation && a.previousTranslation.trim()) {
                const prevClean = escapeCell(a.previousTranslation);
                const statusTag = a.previousStatus ? ` *(${a.previousStatus})*` : "";
                transCell += `<br>↳ ⚠️ *Replaces:* ~~\`${prevClean}\`~~${statusTag}`;
              }
              return `| \`${escapeCell(a.key)}\` | ${escapeCell(a.context)} | ${escapeCell(a.source)} | ${transCell} |`;
            }).join("\n");

            const overwriteCount = accepted.filter(a => a.previousTranslation && a.previousTranslation.trim()).length;
            const newCount = accepted.length - overwriteCount;
            let countSummary = `${accepted.length} string(s)`;
            if (overwriteCount > 0 && newCount > 0) {
              countSummary += ` *(${newCount} new, ${overwriteCount} suggestion(s) on existing)*`;
            } else if (overwriteCount > 0) {
              countSummary += ` *(all ${overwriteCount} suggestion(s) on existing)*`;
            }

            const commentBody =
              `🌐 **New Translation Submission for \`${language}\`**\n\n` +
              `- **Contributor:** ${sanitizedContributor}\n` +
              `- **Strings Submitted:** ${countSummary}\n` +
              `- **Timestamp:** ${formatToIST(new Date())}\n\n` +
              `<details open>\n<summary><b>Click to view translated strings (${accepted.length})</b></summary>\n\n` +
              `| Key | App Context | English Source | Submitted Translation |\n` +
              `| :--- | :--- | :--- | :--- |\n` +
              `${tableRows}\n\n` +
              `</details>\n\n` +
              `👉 [Review & Approve in Portal](https://${env.GITHUB_OWNER || "AMit-KP"}.github.io/${env.GITHUB_REPO || "Tunetastic"}/#admin)`;

            const owner = env.GITHUB_OWNER || "AMit-KP";
            const repo = env.GITHUB_REPO || "Tunetastic";
            const issueNum = String(env.TRACKER_ISSUE_NUMBER || "152");
            const workflowRef = env.GITHUB_WORKFLOW_REF || "master";

            // Attempt to dispatch GitHub Actions workflow so comment is posted by github-actions[bot]
            let dispatched = false;
            try {
              const dispatchRes = await fetch(`https://api.github.com/repos/${owner}/${repo}/actions/workflows/notify-submission.yml/dispatches`, {
                method: "POST",
                headers: {
                  "Authorization": `Bearer ${env.GITHUB_TOKEN}`,
                  "Accept": "application/vnd.github+json",
                  "User-Agent": "Tunetastic-L10n-Bot",
                  "Content-Type": "application/json"
                },
                body: JSON.stringify({
                  ref: workflowRef,
                  inputs: {
                    commentBody: commentBody,
                    issueNumber: issueNum
                  }
                })
              });
              if (dispatchRes.status === 204 || dispatchRes.ok) {
                dispatched = true;
              } else {
                const errText = await dispatchRes.text();
                console.warn(`Workflow dispatch returned ${dispatchRes.status}: ${errText}. Falling back to direct comment.`);
              }
            } catch (dispErr) {
              console.warn("Workflow dispatch error, falling back to direct comment:", dispErr);
            }

            // Fallback: direct issue comment if workflow dispatch was not triggered
            if (!dispatched) {
              await fetch(`https://api.github.com/repos/${owner}/${repo}/issues/${issueNum}/comments`, {
                method: "POST",
                headers: {
                  "Authorization": `Bearer ${env.GITHUB_TOKEN}`,
                  "User-Agent": "Tunetastic-L10n-Bot",
                  "Content-Type": "application/json"
                },
                body: JSON.stringify({ body: commentBody })
              });
            }
          } catch (botErr) {
            console.error("Failed to post GitHub comment:", botErr);
          }
        }

        return jsonResponse({
          success: true,
          acceptedCount: accepted.length,
          duplicateKeys: duplicates,
          fullSlotKeys: fullSlots
        }, 200, corsHeaders);
      }

      // Single Key Alternative Suggestion
      if (path === "/api/suggest" && request.method === "POST") {
        const { language, key, text, contributor = "Unknown" } = await request.json().catch(() => ({}));
        if (!language || typeof language !== "string" || !/^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,4})?$/.test(language) || !key || text === undefined || typeof text !== "string" || text.length > 4000) {
          return jsonResponse({ error: "Valid language, key, and text (under 4000 chars) required" }, 400, corsHeaders);
        }

        const proposalKey = `proposals:${language}:${key}`;
        const raw = await env.SUBMISSIONS.get(proposalKey);
        let proposals = raw ? JSON.parse(raw) : [];

        if (proposals.length >= 10) {
          return jsonResponse({ error: "Max suggestions reached (10/10) for this string." }, 429, corsHeaders);
        }

        // Strict exact match check
        if (proposals.some(p => p.text === text)) {
          return jsonResponse({ error: "This exact translation has already been suggested." }, 409, corsHeaders);
        }

        const sanitizedContributor = String(contributor || "Unknown")
          .replace(/^@+/, "")
          .replace(/[\r\n`|]/g, "")
          .trim()
          .slice(0, 40) || "Unknown";

        proposals.push({
          id: `p_${Date.now()}_${crypto.randomUUID().slice(0, 8)}`,
          text,
          contributor: sanitizedContributor,
          sessionId,
          timestamp: new Date().toISOString()
        });

        await env.SUBMISSIONS.put(proposalKey, JSON.stringify(proposals));

        // Update proposals summary index & persist contributor credit
        try {
          const summaryKey = `proposals_summary:${language}`;
          const existingRaw = await env.SUBMISSIONS.get(summaryKey);
          const summary = existingRaw ? JSON.parse(existingRaw) : {};
          summary[key] = { count: proposals.length, isFull: proposals.length >= 10 };
          await env.SUBMISSIONS.put(summaryKey, JSON.stringify(summary));
        } catch {}
        try {
          await recordLanguageContributors(env, language, [sanitizedContributor]);
        } catch {}

        return jsonResponse({ success: true, count: proposals.length }, 200, corsHeaders);
      }

      // -----------------------------------------------------------------------
      // 3. ADMIN REVIEW QUEUE (/api/pending, /api/approve)
      // -----------------------------------------------------------------------
      if (path === "/api/pending" && request.method === "GET") {
        if (!(await verifyAdminAuth(request, env))) {
          return jsonResponse({ error: "Unauthorized" }, 401, corsHeaders);
        }

        const owner = env.GITHUB_OWNER || "AMit-KP";
        const repo = env.GITHUB_REPO || "Tunetastic";

        // Automatically sync PR statuses with GitHub (merged vs closed vs open)
        await syncPrStatuses(env, owner, repo);

        // Fetch all pending proposals
        const list = await env.SUBMISSIONS.list({ prefix: "proposals:" });
        const pendingItems = [];
        for (const item of list.keys) {
          // Format: proposals:<lang>:<key>
          const parts = item.name.split(":");
          const lang = parts[1];
          const key = parts.slice(2).join(":");
          const raw = await env.SUBMISSIONS.get(item.name);
          if (raw) {
            pendingItems.push({ language: lang, key, proposals: JSON.parse(raw) });
          }
        }

        // Fetch all approved translations (Combines candidate languages & index with KV get() for instant consistency)
        const approvedPerLang = {};
        const candidateLangs = new Set(["hi-IN", "es-ES", "de-DE", "fr-FR", "ja-JP", "ru-RU", "pt-BR", "it-IT", "zh-CN", "ar-SA"]);
        pendingItems.forEach(p => candidateLangs.add(p.language));

        try {
          const indexedLangsRaw = await env.SUBMISSIONS.get("approved_languages");
          if (indexedLangsRaw) JSON.parse(indexedLangsRaw).forEach(l => candidateLangs.add(l));
        } catch {}

        try {
          const approvedList = await env.SUBMISSIONS.list({ prefix: "approved:" });
          if (approvedList && approvedList.keys) {
            approvedList.keys.forEach(item => candidateLangs.add(item.name.replace("approved:", "")));
          }
        } catch {}

        const mergedPerLang = {};
        for (const lang of candidateLangs) {
          const raw = await env.SUBMISSIONS.get(`approved:${lang}`);
          if (raw) {
            try {
              const data = JSON.parse(raw);
              if (Object.keys(data).length > 0) {
                approvedPerLang[lang] = data;
              }
            } catch {}
          }
          const mergedRaw = await env.SUBMISSIONS.get(`merged:${lang}`);
          if (mergedRaw) {
            try {
              const mData = JSON.parse(mergedRaw);
              if (Object.keys(mData).length > 0) {
                mergedPerLang[lang] = mData;
              }
            } catch {}
          }
        }

        return jsonResponse({ pending: pendingItems, approved: approvedPerLang, merged: mergedPerLang }, 200, corsHeaders);
      }

      if (path === "/api/approve" && request.method === "POST") {
        if (!(await verifyAdminAuth(request, env))) {
          return jsonResponse({ error: "Unauthorized" }, 401, corsHeaders);
        }

        const { language, key, selectedText, contributor, contributors } = await request.json();
        if (!language || !key || selectedText === undefined) {
          return jsonResponse({ error: "Missing required approval fields" }, 400, corsHeaders);
        }

        // Collect all contributors who submitted proposals/suggestions for this key
        const allContribs = new Set();
        if (contributor && contributor !== "Unknown") {
          String(contributor).split(",").forEach(c => {
            const clean = c.replace(/^@+/, "").trim();
            if (clean && clean.toLowerCase() !== "unknown") allContribs.add(clean);
          });
        }
        if (Array.isArray(contributors)) {
          contributors.forEach(c => {
            const clean = String(c || "").replace(/^@+/, "").trim();
            if (clean && clean.toLowerCase() !== "unknown") allContribs.add(clean);
          });
        }

        // Also inspect existing proposals in KV before deleting so no contributor is missed
        try {
          const proposalKey = `proposals:${language}:${key}`;
          const existingPropsRaw = await env.SUBMISSIONS.get(proposalKey);
          if (existingPropsRaw) {
            const existingProps = JSON.parse(existingPropsRaw);
            if (Array.isArray(existingProps)) {
              existingProps.forEach(p => {
                const clean = String(p.contributor || "").replace(/^@+/, "").trim();
                if (clean && clean.toLowerCase() !== "unknown") allContribs.add(clean);
              });
            }
          }
        } catch (e) {
          console.warn("Could not read proposals during approve:", e);
        }

        const contributorsList = Array.from(allContribs);
        const combinedContributor = contributorsList.length > 0
          ? contributorsList.join(", ")
          : (contributor || "Unknown");

        // Save into approved:<lang>
        const approvedKey = `approved:${language}`;
        const existingRaw = await env.SUBMISSIONS.get(approvedKey);
        const approvedMap = existingRaw ? JSON.parse(existingRaw) : {};

        // If this key was already approved, merge previous contributors so everyone keeps credit
        const prevApproved = approvedMap[key];
        if (prevApproved) {
          if (Array.isArray(prevApproved.contributors)) {
            prevApproved.contributors.forEach(c => {
              const clean = String(c || "").replace(/^@+/, "").trim();
              if (clean && clean.toLowerCase() !== "unknown") allContribs.add(clean);
            });
          } else if (prevApproved.contributor && prevApproved.contributor !== "Unknown") {
            String(prevApproved.contributor).split(",").forEach(c => {
              const clean = c.replace(/^@+/, "").trim();
              if (clean && clean.toLowerCase() !== "unknown") allContribs.add(clean);
            });
          }
        }

        const finalContributorsList = Array.from(allContribs);
        const finalCombinedContributor = finalContributorsList.length > 0
          ? finalContributorsList.join(", ")
          : (contributor || "Unknown");

        const updatedApprovedEntry = {
          value: selectedText,
          translation: selectedText,
          contributor: finalCombinedContributor,
          contributors: finalContributorsList.length > 0 ? finalContributorsList : [finalCombinedContributor],
          approvedAt: new Date().toISOString()
        };

        // If string was previously linked to a PR and text changed, reset prNumber so it is marked Ready to Sync
        if (prevApproved && prevApproved.prNumber && prevApproved.value !== selectedText) {
          updatedApprovedEntry.previousPrNumber = prevApproved.prNumber;
          // prNumber omitted so it can be synced in the next PR
        } else if (prevApproved && prevApproved.prNumber) {
          updatedApprovedEntry.prNumber = prevApproved.prNumber;
          updatedApprovedEntry.prUrl = prevApproved.prUrl;
          updatedApprovedEntry.prBranch = prevApproved.prBranch;
          updatedApprovedEntry.prState = prevApproved.prState;
          updatedApprovedEntry.syncedAt = prevApproved.syncedAt;
        }

        approvedMap[key] = updatedApprovedEntry;
        await env.SUBMISSIONS.put(approvedKey, JSON.stringify(approvedMap));

        // Maintain approved_languages index for zero-lag instant lookups
        try {
          const indexedLangsRaw = await env.SUBMISSIONS.get("approved_languages");
          const indexedLangs = indexedLangsRaw ? JSON.parse(indexedLangsRaw) : [];
          if (!indexedLangs.includes(language)) {
            indexedLangs.push(language);
            await env.SUBMISSIONS.put("approved_languages", JSON.stringify(indexedLangs));
          }
        } catch {}

        // Maintain persistent per-language contributor credits
        try {
          await recordLanguageContributors(env, language, finalContributorsList);
        } catch {}

        // Delete proposals for this key since it is now approved
        await env.SUBMISSIONS.delete(`proposals:${language}:${key}`);

        // Clean up proposals summary index
        try {
          const summaryKey = `proposals_summary:${language}`;
          const existingRaw = await env.SUBMISSIONS.get(summaryKey);
          if (existingRaw) {
            const summary = JSON.parse(existingRaw);
            delete summary[key];
            await env.SUBMISSIONS.put(summaryKey, JSON.stringify(summary));
          }
        } catch {}

        return jsonResponse({ success: true, key, approvedValue: selectedText }, 200, corsHeaders);
      }

      // Clear / Reject all proposals for a single key
      if ((path === "/api/reject" || path === "/api/clear-proposals") && request.method === "POST") {
        if (!(await verifyAdminAuth(request, env))) {
          return jsonResponse({ error: "Unauthorized" }, 401, corsHeaders);
        }

        const { language, key } = await request.json();
        if (!language || !key) {
          return jsonResponse({ error: "Missing language or key" }, 400, corsHeaders);
        }

        // Preserve contributor credits even when dismissing/rejecting proposals
        const proposalKey = `proposals:${language}:${key}`;
        try {
          const existingPropsRaw = await env.SUBMISSIONS.get(proposalKey);
          if (existingPropsRaw) {
            const existingProps = JSON.parse(existingPropsRaw);
            if (Array.isArray(existingProps)) {
              await recordLanguageContributors(env, language, existingProps.map(p => p.contributor));
            }
          }
        } catch {}

        // Delete proposals for this key
        await env.SUBMISSIONS.delete(proposalKey);

        // Clean up proposals summary index
        try {
          const summaryKey = `proposals_summary:${language}`;
          const existingRaw = await env.SUBMISSIONS.get(summaryKey);
          if (existingRaw) {
            const summary = JSON.parse(existingRaw);
            delete summary[key];
            await env.SUBMISSIONS.put(summaryKey, JSON.stringify(summary));
          }
        } catch {}

        return jsonResponse({ success: true, key }, 200, corsHeaders);
      }

      // Batch Clear all proposals
      if (path === "/api/clear-all" && request.method === "POST") {
        if (!(await verifyAdminAuth(request, env))) {
          return jsonResponse({ error: "Unauthorized" }, 401, corsHeaders);
        }
        const { language } = await request.json();
        const prefix = language ? `proposals:${language}:` : "proposals:";
        const list = await env.SUBMISSIONS.list({ prefix });
        const contribsByLang = new Map();
        for (const item of list.keys) {
          try {
            const parts = item.name.split(":");
            const itemLang = parts[1];
            const rawProps = await env.SUBMISSIONS.get(item.name);
            if (itemLang && rawProps) {
              const propsArr = JSON.parse(rawProps);
              if (Array.isArray(propsArr)) {
                if (!contribsByLang.has(itemLang)) contribsByLang.set(itemLang, []);
                propsArr.forEach(p => contribsByLang.get(itemLang).push(p.contributor));
              }
            }
          } catch {}
          await env.SUBMISSIONS.delete(item.name);
        }
        for (const [cLang, names] of contribsByLang.entries()) {
          try {
            await recordLanguageContributors(env, cLang, names);
          } catch {}
        }
        if (language) {
          await env.SUBMISSIONS.delete(`proposals_summary:${language}`);
        }
        return jsonResponse({ success: true, count: list.keys.length }, 200, corsHeaders);
      }

      // -----------------------------------------------------------------------
      // 4. AUTOMATED PULL REQUEST CREATION (/api/sync-pr)
      // -----------------------------------------------------------------------
      if (path === "/api/sync-pr" && request.method === "POST") {
        if (!(await verifyAdminAuth(request, env))) {
          return jsonResponse({ error: "Unauthorized" }, 401, corsHeaders);
        }

        const owner = env.GITHUB_OWNER || "AMit-KP";
        const repo = env.GITHUB_REPO || "Tunetastic";
        const baseBranch = "feature/localization";

        let bodyJson = {};
        try {
          bodyJson = await request.json();
        } catch {}

        const targetLang = (bodyJson.language && bodyJson.language !== "all" && /^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,4})?$/.test(bodyJson.language)) ? bodyJson.language : null;

        const approvedPerLang = {};
        const contributorsSet = new Set();
        const langSummaries = [];

        const addContributorsFromItem = (v) => {
          if (!v) return;
          if (Array.isArray(v.contributors)) {
            v.contributors.forEach(c => {
              const clean = String(c || "").replace(/^@+/, "").trim();
              if (clean && clean.toLowerCase() !== "unknown") contributorsSet.add(clean);
            });
          }
          if (v.contributor && v.contributor !== "Unknown") {
            String(v.contributor).split(",").forEach(c => {
              const clean = c.replace(/^@+/, "").trim();
              if (clean && clean.toLowerCase() !== "unknown") contributorsSet.add(clean);
            });
          }
        };

        if (targetLang) {
          const raw = await env.SUBMISSIONS.get(`approved:${targetLang}`);
          if (raw) {
            const data = JSON.parse(raw);
            const count = Object.keys(data).length;
            if (count > 0) {
              approvedPerLang[targetLang] = data;
              for (const v of Object.values(data)) {
                addContributorsFromItem(v);
              }
              langSummaries.push(`- **${getLanguageLabel(targetLang)}**: ${count} string(s)`);
            }
          }
        } else {
          const candidateLangs = new Set(["hi-IN", "es-ES", "de-DE", "fr-FR", "ja-JP", "ru-RU", "pt-BR", "it-IT", "zh-CN", "ar-SA"]);
          try {
            const indexedLangsRaw = await env.SUBMISSIONS.get("approved_languages");
            if (indexedLangsRaw) JSON.parse(indexedLangsRaw).forEach(l => candidateLangs.add(l));
          } catch {}
          try {
            const list = await env.SUBMISSIONS.list({ prefix: "approved:" });
            if (list && list.keys) list.keys.forEach(k => candidateLangs.add(k.name.replace("approved:", "")));
          } catch {}

          for (const lang of candidateLangs) {
            const raw = await env.SUBMISSIONS.get(`approved:${lang}`);
            if (raw) {
              try {
                const data = JSON.parse(raw);
                const count = Object.keys(data).length;
                if (count > 0) {
                  approvedPerLang[lang] = data;
                  for (const v of Object.values(data)) {
                    addContributorsFromItem(v);
                  }
                  langSummaries.push(`- **${getLanguageLabel(lang)}**: ${count} string(s)`);
                }
              } catch {}
            }
          }
        }

        if (Object.keys(approvedPerLang).length === 0) {
          return jsonResponse({ error: targetLang ? `No approved translations found for ${targetLang}.` : "No translations found in approved queue." }, 400, corsHeaders);
        }

        // Include persisted contributors (even those whose proposals were dismissed or superseded)
        for (const lang of Object.keys(approvedPerLang)) {
          try {
            const persisted = await getLanguageContributors(env, lang);
            persisted.forEach(name => {
              const lower = name ? name.toLowerCase() : "";
              if (lower && lower !== "unknown" && lower !== "anonymous") contributorsSet.add(name);
            });
          } catch {}
        }

        // 1. Get HEAD commit of base branch
        const refRes = await fetch(`https://api.github.com/repos/${owner}/${repo}/git/ref/heads/${baseBranch}`, {
          headers: {
            "Authorization": `Bearer ${env.GITHUB_TOKEN}`,
            "User-Agent": "Tunetastic-L10n-Bot"
          }
        });
        if (!refRes.ok) {
          return jsonResponse({ error: `Could not fetch branch ${baseBranch}: ${await refRes.text()}` }, 500, corsHeaders);
        }
        const refData = await refRes.json();
        const baseSha = refData.object.sha;

        // 2. Create new branch: l10n/sync-<lang>-<timestamp> or l10n/community-sync-<timestamp>
        const syncBranch = targetLang ? `l10n/sync-${targetLang}-${Date.now()}` : `l10n/community-sync-${Date.now()}`;
        const createBranchRes = await fetch(`https://api.github.com/repos/${owner}/${repo}/git/refs`, {
          method: "POST",
          headers: {
            "Authorization": `Bearer ${env.GITHUB_TOKEN}`,
            "User-Agent": "Tunetastic-L10n-Bot",
            "Content-Type": "application/json"
          },
          body: JSON.stringify({
            ref: `refs/heads/${syncBranch}`,
            sha: baseSha
          })
        });
        if (!createBranchRes.ok) {
          return jsonResponse({ error: `Could not create branch ${syncBranch}: ${await createBranchRes.text()}` }, 500, corsHeaders);
        }

        // 3. For each language, update Strings/<lang>/Resources.resw
        let enUsXml = "";
        const enUsRes = await fetch(`https://api.github.com/repos/${owner}/${repo}/contents/Strings/en-US/Resources.resw?ref=${syncBranch}`, {
          headers: { "Authorization": `Bearer ${env.GITHUB_TOKEN}`, "User-Agent": "Tunetastic-L10n-Bot" }
        });
        if (enUsRes.ok) {
          const enData = await enUsRes.json();
          enUsXml = atob(enData.content.replace(/\n/g, ""));
        }

        for (const [lang, translationsMap] of Object.entries(approvedPerLang)) {
          const filePath = `Strings/${lang}/Resources.resw`;
          let existingXml = enUsXml;
          let fileSha = undefined;

          const fileRes = await fetch(`https://api.github.com/repos/${owner}/${repo}/contents/${filePath}?ref=${syncBranch}`, {
            headers: { "Authorization": `Bearer ${env.GITHUB_TOKEN}`, "User-Agent": "Tunetastic-L10n-Bot" }
          });
          if (fileRes.ok) {
            const fileData = await fileRes.json();
            existingXml = atob(fileData.content.replace(/\n/g, ""));
            fileSha = fileData.sha;
          }

          const dict = {};
          for (const [k, obj] of Object.entries(translationsMap)) {
            dict[k] = obj.value;
          }

          const updatedXml = mergeReswXml(existingXml, dict);
          const encodedContent = btoa(unescape(encodeURIComponent(updatedXml)));

          const commitBody = {
            message: `chore(l10n): update ${lang} community translations`,
            content: encodedContent,
            branch: syncBranch
          };
          if (fileSha) commitBody.sha = fileSha;

          await fetch(`https://api.github.com/repos/${owner}/${repo}/contents/${filePath}`, {
            method: "PUT",
            headers: {
              "Authorization": `Bearer ${env.GITHUB_TOKEN}`,
              "User-Agent": "Tunetastic-L10n-Bot",
              "Content-Type": "application/json"
            },
            body: JSON.stringify(commitBody)
          });
        }

        // 4. Create Pull Request
        const contributorsList = Array.from(contributorsSet)
          .map(c => String(c).replace(/[@\r\n`|]/g, "").trim().slice(0, 40))
          .filter(Boolean);

        let prTitle = "";
        if (targetLang) {
          const targetCount = Object.keys(approvedPerLang[targetLang] || {}).length;
          const targetLabel = getLanguageLabel(targetLang);
          const stringLabel = targetCount === 1 ? "1 string" : `${targetCount} strings`;
          prTitle = `Sync community translations: ${targetLabel} (${stringLabel})`;
        } else {
          const langCodes = Object.keys(approvedPerLang);
          const langCount = langCodes.length;
          const langCountLabel = langCount === 1 ? "1 language" : `${langCount} languages`;
          const langListStr = langCodes.map(l => getLanguageLabel(l)).join(", ");
          let totalStrings = 0;
          for (const map of Object.values(approvedPerLang)) {
            totalStrings += Object.keys(map).length;
          }
          const totalStringsLabel = totalStrings === 1 ? "1 string" : `${totalStrings} strings`;
          prTitle = `Sync community translations: ${langCountLabel} [${langListStr}] (${totalStringsLabel})`;
        }

        const prBody =
          `## 🌐 Community Localization Sync\n\n` +
          `This Pull Request imports verified translations approved in the Community Localization Studio.\n\n` +
          `### Languages Updated:\n` +
          `${langSummaries.join("\n")}\n\n` +
          `### Community Contributors:\n` +
          `${contributorsList.length > 0 ? contributorsList.join(", ") : "Anonymous Community Members"}\n\n` +
          `---\n*Created automatically by Tunetastic Localization Studio*`;

        const prRes = await fetch(`https://api.github.com/repos/${owner}/${repo}/pulls`, {
          method: "POST",
          headers: {
            "Authorization": `Bearer ${env.GITHUB_TOKEN}`,
            "User-Agent": "Tunetastic-L10n-Bot",
            "Content-Type": "application/json"
          },
          body: JSON.stringify({
            title: prTitle,
            head: syncBranch,
            base: baseBranch,
            body: prBody
          })
        });

        if (!prRes.ok) {
          return jsonResponse({ error: `Branch was created but PR opening failed: ${await prRes.text()}` }, 500, corsHeaders);
        }

        const prData = await prRes.json();

        // 5. Track which approved change is linked to which PR!
        for (const [lang, translationsMap] of Object.entries(approvedPerLang)) {
          const approvedKey = `approved:${lang}`;
          const currentRaw = await env.SUBMISSIONS.get(approvedKey);
          if (currentRaw) {
            const currentMap = JSON.parse(currentRaw);
            for (const k of Object.keys(translationsMap)) {
              if (currentMap[k]) {
                currentMap[k].prNumber = prData.number;
                currentMap[k].prUrl = prData.html_url;
                currentMap[k].prBranch = syncBranch;
                currentMap[k].prState = "open";
                currentMap[k].syncedAt = new Date().toISOString();
              }
            }
            await env.SUBMISSIONS.put(approvedKey, JSON.stringify(currentMap));
          }
        }

        return jsonResponse({
          success: true,
          pr_url: prData.html_url,
          pr_number: prData.number,
          branch: syncBranch,
          language: targetLang || "all"
        }, 200, corsHeaders);
      }

      // -----------------------------------------------------------------------
      
      // Un-approve / Delete single approved key
      if ((path === "/api/unapprove" || path === "/api/delete-approved") && request.method === "POST") {
        if (!(await verifyAdminAuth(request, env))) {
          return jsonResponse({ error: "Unauthorized" }, 401, corsHeaders);
        }
        const { language, key } = await request.json();
        if (!language || !key) {
          return jsonResponse({ error: "Missing language or key" }, 400, corsHeaders);
        }
        const approvedKey = `approved:${language}`;
        const raw = await env.SUBMISSIONS.get(approvedKey);
        if (raw) {
          const map = JSON.parse(raw);
          delete map[key];
          if (Object.keys(map).length === 0) {
            await env.SUBMISSIONS.delete(approvedKey);
          } else {
            await env.SUBMISSIONS.put(approvedKey, JSON.stringify(map));
          }
        }
        return jsonResponse({ success: true, key }, 200, corsHeaders);
      }

      // 5. POST-MERGE SAFE CLEANUP (/api/cleanup-synced)
      // -----------------------------------------------------------------------
      if (path === "/api/cleanup-synced" && request.method === "POST") {
        if (!(await verifyAdminAuth(request, env))) {
          return jsonResponse({ error: "Unauthorized" }, 401, corsHeaders);
        }

        const { verifiedKeys = {} } = await request.json();
        // verifiedKeys: { "es-ES": ["Key1", "Key2"] }
        for (const [lang, keys] of Object.entries(verifiedKeys)) {
          const approvedKey = `approved:${lang}`;
          const existingRaw = await env.SUBMISSIONS.get(approvedKey);
          if (existingRaw) {
            const map = JSON.parse(existingRaw);
            for (const k of keys) delete map[k];
            if (Object.keys(map).length === 0) {
              await env.SUBMISSIONS.delete(approvedKey);
            } else {
              await env.SUBMISSIONS.put(approvedKey, JSON.stringify(map));
            }
          }
        }
        return jsonResponse({ success: true, message: "Safely purged verified synced keys from KV." }, 200, corsHeaders);
      }

      return jsonResponse({ error: "Not found", routes: ["/api/draft", "/api/drafts/resume", "/api/status", "/api/home-status", "/api/submit", "/api/suggest", "/api/pending", "/api/approve", "/api/sync-pr", "/api/cleanup-synced"] }, 404, corsHeaders);
    } catch (err) {
      return jsonResponse({ error: err.message }, 500, corsHeaders);
    }
  }
};
