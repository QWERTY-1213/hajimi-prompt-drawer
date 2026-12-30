// extract-social.mjs — 抖音 / B站提示词链接提取器（Node 24 零第三方依赖）
// 安全边界：仅允许 HTTPS + 默认 443 端口 + 官方白名单域名 + 严格 IPv4/IPv6 内网拦截 + DNS 固定连接防重绑定 + 输入/响应体上限 + 全局超时。
import { lookup } from "node:dns/promises";
import https from "node:https";
import { isIP } from "node:net";

const ALLOWED_HOSTS = new Set([
  "www.bilibili.com",
  "bilibili.com",
  "m.bilibili.com",
  "b23.tv",
  "api.bilibili.com",
  "www.douyin.com",
  "douyin.com",
  "v.douyin.com",
  "www.iesdouyin.com",
  "iesdouyin.com",
]);

const MAX_STDIN_BYTES = 32 * 1024;
const MAX_RESPONSE_BYTES = 1500 * 1024;
const GLOBAL_DEADLINE_MS = 16_000;

const UA_DESKTOP =
  "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/139.0.0.0 Safari/537.36";
const UA_MOBILE =
  "Mozilla/5.0 (iPhone; CPU iPhone OS 18_2 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.2 Mobile/15E148 Safari/604.1";

function isPrivateOrLoopbackIpv4(ip) {
  const parts = ip.split(".").map(Number);
  if (parts.length !== 4 || parts.some((n) => !Number.isInteger(n) || n < 0 || n > 255)) return true;
  const [a, b] = parts;
  if (a === 0 || a === 10 || a === 127) return true;
  if (a === 169 && b === 254) return true;
  if (a === 172 && b >= 16 && b <= 31) return true;
  if (a === 192 && b === 168) return true;
  if (a === 100 && b >= 64 && b <= 127) return true;
  if (a >= 224) return true; // Multicast & reserved
  // Note: 198.18.0.0/15 is used by local TUN fake-ip proxies for public domains; allowed only after strict host allowlist.
  return false;
}

function expandIpv6ToHextets(ip) {
  const zoneIdx = ip.indexOf("%");
  const clean = (zoneIdx >= 0 ? ip.slice(0, zoneIdx) : ip).toLowerCase();
  const halves = clean.split("::");
  if (halves.length > 2) return null;

  const parsePart = (segment) => {
    if (!segment) return [];
    const tokens = segment.split(":");
    const out = [];
    for (let i = 0; i < tokens.length; i++) {
      const tok = tokens[i];
      if (tok.includes(".")) {
        if (i !== tokens.length - 1) return null;
        const v4 = tok.split(".").map(Number);
        if (v4.length !== 4 || v4.some((n) => !Number.isInteger(n) || n < 0 || n > 255)) return null;
        out.push((v4[0] << 8) | v4[1], (v4[2] << 8) | v4[3]);
      } else {
        if (!/^[0-9a-f]{1,4}$/.test(tok)) return null;
        out.push(parseInt(tok, 16));
      }
    }
    return out;
  };

  const left = parsePart(halves[0]);
  const right = halves.length === 2 ? parsePart(halves[1]) : [];
  if (!left || !right) return null;
  if (halves.length === 1) return left.length === 8 ? left : null;
  const missing = 8 - (left.length + right.length);
  if (missing < 1) return null;
  return [...left, ...new Array(missing).fill(0), ...right];
}

export function isPrivateOrLoopbackIp(ip) {
  if (!ip || typeof ip !== "string") return true;
  const trimmed = ip.trim();
  const ver = isIP(trimmed.split("%")[0]);
  if (ver === 4) return isPrivateOrLoopbackIpv4(trimmed);
  if (ver !== 6) return true;

  const h = expandIpv6ToHextets(trimmed);
  if (!h) return true;

  // ::/128 (unspecified) & ::1/128 (loopback)
  const isAllZeroFirst7 = h.slice(0, 7).every((x) => x === 0);
  if (isAllZeroFirst7 && (h[7] === 0 || h[7] === 1)) return true;

  // ::ffff:0:0/96 (IPv4-mapped IPv6, both dotted and hex forms)
  if (h[0] === 0 && h[1] === 0 && h[2] === 0 && h[3] === 0 && h[4] === 0 && h[5] === 0xffff) {
    const v4 = `${(h[6] >> 8) & 0xff}.${h[6] & 0xff}.${(h[7] >> 8) & 0xff}.${h[7] & 0xff}`;
    return isPrivateOrLoopbackIpv4(v4);
  }

  // fc00::/7 (ULA), fe80::/10 (link-local: fe80..febf), ff00::/8 (multicast), fec0::/10 (deprecated site-local)
  if ((h[0] & 0xfe00) === 0xfc00) return true;
  if ((h[0] & 0xffc0) === 0xfe80) return true;
  if ((h[0] & 0xffc0) === 0xfec0) return true;
  if ((h[0] & 0xff00) === 0xff00) return true;
  return false;
}

function normalizeAndValidateUrl(raw) {
  try {
    const u = new URL(raw);
    if (u.protocol === "http:") u.protocol = "https:";
    if (u.protocol !== "https:") return null;
    if (u.port && u.port !== "443") return null;
    if (!ALLOWED_HOSTS.has(u.hostname.toLowerCase())) return null;
    return u.toString();
  } catch {
    return null;
  }
}

async function resolveAndPinPublicDns(urlStr) {
  const host = new URL(urlStr).hostname;
  const addrs = await lookup(host, { all: true });
  if (!addrs || addrs.length === 0) throw new Error(`DNS 解析为空：${host}`);
  for (const rec of addrs) {
    if (isPrivateOrLoopbackIp(rec.address)) {
      throw new Error(`拦截解析到内网/回环地址：${host} -> ${rec.address}`);
    }
  }
  const preferred = addrs.find((r) => r.family === 4) || addrs[0];
  return { address: preferred.address, family: preferred.family };
}

function httpsRequestPinned(urlStr, options, pinned, deadlineSignal, maxBytes = MAX_RESPONSE_BYTES) {
  return new Promise((resolvePromise, rejectPromise) => {
    if (deadlineSignal?.aborted) {
      rejectPromise(new Error("请求已超时或取消"));
      return;
    }

    const u = new URL(urlStr);
    const headers = {
      "Accept-Encoding": "identity",
      ...(options.headers || {}),
      Host: u.hostname,
    };

    const req = https.request(
      {
        protocol: "https:",
        hostname: u.hostname,
        port: 443,
        path: u.pathname + u.search,
        method: options.method || "GET",
        headers,
        servername: u.hostname,
        autoSelectFamily: false,
        lookup: (_hostname, opts, cb) => {
          if (opts && opts.all) {
            cb(null, [{ address: pinned.address, family: pinned.family }]);
          } else {
            cb(null, pinned.address, pinned.family);
          }
        },
      },
      (res) => {
        const status = res.statusCode || 0;
        const headerMap = new Map();
        for (const [k, v] of Object.entries(res.headers || {})) {
          headerMap.set(k.toLowerCase(), Array.isArray(v) ? v.join(", ") : String(v ?? ""));
        }
        const wrappedHeaders = { get: (name) => headerMap.get(String(name).toLowerCase()) ?? null };

        // For 3xx redirects, drain/discard quickly without buffering full body
        if (status >= 300 && status < 400) {
          res.resume();
          resolvePromise({ status, headers: wrappedHeaders, _text: "" });
          return;
        }

        const chunks = [];
        let total = 0;
        let settled = false;
        const finishErr = (err) => {
          if (settled) return;
          settled = true;
          req.destroy();
          rejectPromise(err);
        };

        res.on("data", (chunk) => {
          total += chunk.byteLength;
          if (total > maxBytes) {
            finishErr(new Error(`响应体超过上限（>${Math.round(maxBytes / 1024)}KB）`));
            return;
          }
          chunks.push(chunk);
        });
        res.on("end", () => {
          if (settled) return;
          settled = true;
          const text = Buffer.concat(chunks, total).toString("utf8");
          resolvePromise({ status, headers: wrappedHeaders, _text: text });
        });
        res.on("error", finishErr);
      }
    );

    const onAbort = () => {
      req.destroy(new Error("请求超时或已取消"));
    };
    if (deadlineSignal) {
      deadlineSignal.addEventListener("abort", onAbort, { once: true });
      req.on("close", () => deadlineSignal.removeEventListener("abort", onAbort));
    }

    req.on("error", (err) => rejectPromise(err));
    req.end();
  });
}

async function readBoundedText(resp) {
  return typeof resp?._text === "string" ? resp._text : "";
}

async function safeFetch(url, options = {}, deadlineSignal, maxRedirects = 5) {
  let current = normalizeAndValidateUrl(url);
  if (!current) throw new Error(`拦截非白名单或非 HTTPS 链接：${url}`);

  for (let i = 0; i <= maxRedirects; i++) {
    const pinned = await resolveAndPinPublicDns(current);
    const resp = await httpsRequestPinned(current, options, pinned, deadlineSignal, MAX_RESPONSE_BYTES);
    if (resp.status >= 300 && resp.status < 400) {
      const loc = resp.headers.get("location");
      if (!loc) return { resp, finalUrl: current };
      const nextRaw = new URL(loc, current).toString();
      const nextSafe = normalizeAndValidateUrl(nextRaw);
      if (!nextSafe) throw new Error(`拦截非白名单域名跳转：${nextRaw}`);
      current = nextSafe;
      continue;
    }
    return { resp, finalUrl: current };
  }
  throw new Error("重定向次数过多");
}

function scorePromptLikelihood(text) {
  if (!text) return 0;
  let score = Math.min(text.length, 600) / 100;
  const cues = [
    "提示词", "prompt", "角色", "指令", "要求", "约束", "输出格式", "步骤",
    "禁止", "不要", "模板", "系统提示", "<", "{{", "###", "1.", "第一", "角色设定"
  ];
  const lower = text.toLowerCase();
  for (const cue of cues) if (lower.includes(cue)) score += 3;
  return score;
}

function decodeHtmlEntities(str) {
  return String(str || "")
    .replace(/&quot;/g, '"')
    .replace(/&#39;/g, "'")
    .replace(/&amp;/g, "&")
    .replace(/&lt;/g, "<")
    .replace(/&gt;/g, ">")
    .replace(/\\u002F/g, "/");
}

async function extractBilibili(rawInput, signal) {
  let bvid = (rawInput.match(/BV1[0-9A-Za-z]{9}/)?.[0]) || "";
  let resolvedUrl = "";

  if (!bvid) {
    const shortMatch = rawInput.match(/https?:\/\/b23\.tv\/[0-9A-Za-z_-]+/i);
    if (shortMatch) {
      try {
        const { finalUrl } = await safeFetch(shortMatch[0], { headers: { "User-Agent": UA_DESKTOP } }, signal);
        resolvedUrl = finalUrl;
        bvid = (finalUrl.match(/BV1[0-9A-Za-z]{9}/)?.[0]) || "";
      } catch (err) {
        return { ok: false, platform: "B站", error: `解析 b23.tv 短链失败：${err.message}` };
      }
    }
  }

  if (!bvid) {
    return { ok: false, platform: "B站", error: "未识别到有效的 B站 BV号或 b23.tv 短链。" };
  }

  const canonicalUrl = resolvedUrl || `https://www.bilibili.com/video/${bvid}`;
  let viewJson;
  try {
    const viewRes = await safeFetch(`https://api.bilibili.com/x/web-interface/view?bvid=${encodeURIComponent(bvid)}`, {
      headers: { "User-Agent": UA_DESKTOP, Referer: "https://www.bilibili.com/" },
    }, signal);
    viewJson = JSON.parse(await readBoundedText(viewRes.resp));
  } catch (err) {
    return { ok: false, platform: "B站", url: canonicalUrl, error: `拉取 B站视频信息失败：${err.message}` };
  }

  if (viewJson.code !== 0 || !viewJson.data) {
    return { ok: false, platform: "B站", url: canonicalUrl, error: `B站接口返回错误：${viewJson.message || viewJson.code}` };
  }

  const d = viewJson.data;
  const title = d.title || bvid;
  const author = d.owner?.name || "";
  const aid = d.aid;
  const desc = (d.desc || "").trim();
  const candidates = [];

  if (desc) {
    candidates.push({ label: `视频简介（${desc.length} 字）`, text: desc, score: scorePromptLikelihood(desc) + 2 });
  }

  let commentWarning = "";
  if (aid) {
    try {
      const rRes = await safeFetch(
        `https://api.bilibili.com/x/v2/reply?type=1&oid=${encodeURIComponent(aid)}&sort=2&ps=15`,
        { headers: { "User-Agent": UA_DESKTOP, Referer: canonicalUrl } },
        signal
      );
      const rJson = JSON.parse(await readBoundedText(rRes.resp));
      if (rJson.code === 0 && rJson.data) {
        const upMid = d.owner?.mid;
        const rawReplies = [];
        if (rJson.data.upper?.top) rawReplies.push({ tag: "📌 UP主置顶评论", r: rJson.data.upper.top, boost: 12 });
        for (const item of rJson.data.top_replies || []) rawReplies.push({ tag: "📌 置顶评论", r: item, boost: 10 });
        for (const item of rJson.data.replies || []) {
          const isUp = upMid && item.mid === upMid;
          rawReplies.push({ tag: isUp ? "👤 UP主评论" : "💬 高赞评论", r: item, boost: isUp ? 8 : 0 });
        }
        const seen = new Set();
        for (const entry of rawReplies) {
          const msg = (entry.r?.content?.message || "").trim();
          if (!msg || msg.length < 18 || seen.has(msg)) continue;
          seen.add(msg);
          const uname = entry.r?.member?.uname || "";
          candidates.push({
            label: `${entry.tag}${uname ? ` (${uname})` : ""} · ${msg.length} 字`,
            text: msg,
            score: scorePromptLikelihood(msg) + entry.boost,
          });
        }
      } else {
        commentWarning = "评论区需登录或触发风控，仅提取了视频简介";
      }
    } catch {
      commentWarning = "评论区暂未拉取成功，已保留视频简介";
    }
  }

  candidates.sort((a, b) => b.score - a.score);
  const cleanCandidates = candidates.slice(0, 8).map(({ label, text }) => ({ label, text }));

  if (cleanCandidates.length === 0) {
    return {
      ok: false,
      platform: "B站",
      title,
      author,
      url: canonicalUrl,
      extractedText: "",
      error: "该 B站视频简介为空且评论区未抓到文字。若提示词写在视频画面或口播里，请直接复制评论区文字或截屏转文字后保存。",
    };
  }

  return {
    ok: true,
    platform: "B站",
    title,
    author,
    url: canonicalUrl,
    extractedText: cleanCandidates[0].text,
    candidates: cleanCandidates,
    warning: commentWarning || "如提示词藏在视频画面/字幕里（接口抓不到画面），建议直接复制原文或点「📱 手机传词」发到电脑。",
  };
}

async function extractDouyin(rawInput, signal) {
  const urlMatch = rawInput.match(/https?:\/\/(?:v\.douyin\.com|www\.douyin\.com|douyin\.com|www\.iesdouyin\.com)\/[^\s"'<>]+/i);
  if (!urlMatch) {
    return { ok: false, platform: "抖音", error: "未识别到抖音链接（支持 v.douyin.com 分享口令或 douyin.com/video/ 链接）。" };
  }

  const rawUrl = urlMatch[0].replace(/[，。！？、》）】]+$/, "");
  let finalUrl = rawUrl;
  try {
    const { finalUrl: resolved } = await safeFetch(rawUrl, { headers: { "User-Agent": UA_MOBILE } }, signal);
    finalUrl = resolved;
  } catch (err) {
    return {
      ok: false,
      platform: "抖音",
      url: rawUrl,
      extractedText: rawInput,
      error: `解析抖音短链失败（${err.message}）。请直接复制文案粘到下方保存。`,
    };
  }

  const idMatch = finalUrl.match(/\/(?:video|note|slides)\/(\d{10,24})/) || finalUrl.match(/modal_id=(\d{10,24})/);
  const itemId = idMatch?.[1] || "";
  const sharePageUrl = itemId ? `https://www.iesdouyin.com/share/video/${itemId}/` : finalUrl;

  let title = "", author = "", desc = "", warning = "";
  try {
    const { resp } = await safeFetch(sharePageUrl, {
      headers: {
        "User-Agent": UA_MOBILE,
        Accept: "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
        "Accept-Language": "zh-CN,zh;q=0.9",
      },
    }, signal);
    const html = await readBoundedText(resp);
    const routerMatch = html.match(/window\._ROUTER_DATA\s*=\s*(\{[\s\S]*?\})<\/script>/);
    if (routerMatch) {
      try {
        const json = JSON.parse(routerMatch[1]);
        for (const val of Object.values(json?.loaderData || {})) {
          const item = val?.videoInfoRes?.item_list?.[0] || val?.aweme_detail;
          if (item) {
            desc = (item.desc || "").trim();
            author = item.author?.nickname || "";
            title = desc.split(/\n|#/)[0].trim().slice(0, 36) || `抖音作品 ${itemId}`;
            break;
          }
        }
      } catch { }
    }
    if (!desc) {
      const metaDesc = html.match(/<meta[^>]+name=["']description["'][^>]+content=["']([^"']+)["']/i)?.[1]
        || html.match(/<title>([^<]+)<\/title>/i)?.[1] || "";
      desc = decodeHtmlEntities(metaDesc).replace(/\s*-\s*抖音\s*$/, "").trim();
    }
  } catch {
    warning = "抖音移动分享页触发验证或限流，已回退解析你粘贴的分享口令文本。";
  }

  const cleanedShareText = rawInput
    .replace(/https?:\/\/\S+/g, "")
    .replace(/复制此链接，打开Dou音搜索，直接观看视频！/g, "")
    .replace(/^\d+\.\d+\s+[A-Za-z@/:.\s]+/gm, "")
    .trim();

  const candidates = [];
  if (desc) candidates.push({ label: `抖音作品文案（${desc.length} 字）`, text: desc });
  if (cleanedShareText && cleanedShareText !== desc) {
    candidates.push({ label: `分享口令原文（${cleanedShareText.length} 字）`, text: cleanedShareText });
  }

  if (candidates.length === 0) {
    return {
      ok: false,
      platform: "抖音",
      url: finalUrl,
      extractedText: rawInput,
      error: "抖音开启了反爬验证或文案为空。建议在手机抖音里复制评论区/图文提示词，用「📱 手机传词」直接发到电脑剪贴板。",
    };
  }

  if (!title) title = candidates[0].text.split(/\n|#/)[0].trim().slice(0, 32) || "抖音提示词";
  if (!warning) {
    warning = "抖音评论区和视频口播无法免登录抓取；若提示词在评论区或画面里，推荐手机复制后通过「📱 手机传词」直发电脑剪贴板。";
  }

  return {
    ok: true,
    platform: "抖音",
    title,
    author: author || "抖音作者",
    url: finalUrl,
    extractedText: candidates[0].text,
    candidates,
    warning,
  };
}

export async function extractSocialInput(rawInput) {
  const input = String(rawInput || "").trim();
  if (!input) return { ok: false, error: "输入为空" };
  if (Buffer.byteLength(input, "utf8") > MAX_STDIN_BYTES) {
    return { ok: false, error: "输入文本超过 32KB 限制" };
  }

  const signal = AbortSignal.timeout(GLOBAL_DEADLINE_MS);
  try {
    if (/bilibili\.com|b23\.tv|BV1[0-9A-Za-z]{9}/i.test(input)) {
      return await extractBilibili(input, signal);
    }
    if (/douyin\.com|iesdouyin\.com/i.test(input)) {
      return await extractDouyin(input, signal);
    }
    return {
      ok: false,
      error: "未识别为 B站或抖音链接。若已经是提示词正文，直接点主界面「⚡ 粘剪贴板」或「＋ 新建」保存即可。",
    };
  } catch (err) {
    return { ok: false, error: `提取超时或网络异常：${err.message}` };
  }
}

if (import.meta.url === `file:///${process.argv[1]?.replace(/\\/g, "/")}` || process.argv[1]?.endsWith("extract-social.mjs")) {
  const chunks = [];
  let total = 0;
  for await (const chunk of process.stdin) {
    const buf = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
    total += buf.byteLength;
    if (total > MAX_STDIN_BYTES) {
      process.stdout.write(JSON.stringify({ ok: false, error: "输入超过 32KB 上限" }));
      process.exit(0);
    }
    chunks.push(buf);
  }
  const raw = Buffer.concat(chunks).toString("utf8");
  const result = await extractSocialInput(raw);
  process.stdout.write(JSON.stringify(result));
}
