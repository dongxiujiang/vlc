/* Run with the 30-second moving color-bar clip already playing on the selected Android device.
   Requires adb, Node.js and Playwright with Chromium. An installed Chrome may be supplied.
   node tools/test-android-rotation.cjs --adb adb --serial SERIAL --out verification/rotation [--chrome PATH]
*/
const { execFileSync } = require("node:child_process");
const fs = require("node:fs");
const path = require("node:path");
const { parseArgs } = require("node:util");
const { chromium } = require("playwright");

const { values } = parseArgs({ options: {
    adb: { type: "string", default: "adb" }, serial: { type: "string" },
    out: { type: "string" }, chrome: { type: "string" },
} });
if (!values.serial || !values.out) throw new Error("Supply --serial and --out.");
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
const adb = (...args) => execFileSync(values.adb, ["-s", values.serial, ...args], { encoding: "utf8", timeout: 30000 }).trim();
const setting = (verb, name, ...value) => adb("shell", "settings", verb, "system", name, ...value);
const restore = (name, value) => value === "null" ? setting("delete", name) : setting("put", name, value);
const output = path.resolve(values.out);

async function captureTurns() {
    const auto = setting("get", "accelerometer_rotation");
    const original = setting("get", "user_rotation");
    const sdk = Number(adb("shell", "getprop", "ro.build.version.sdk"));
    const wm = (...args) => adb("shell", "wm", "user-rotation", ...args);
    const previousMode = sdk >= 30 ? wm() : null;
    if (previousMode !== null && !/^(free|lock [0-3])$/.test(previousMode))
        throw new Error("Cannot read window manager rotation mode.");
    const remote = "/data/local/tmp/vaultmedia-turn-" + process.pid + ".mp4";
    const canRecord = adb("shell", "if test -x /system/bin/screenrecord; then echo yes; fi") === "yes";
    const clips = [];
    try {
        if (previousMode === null) setting("put", "accelerometer_rotation", "0");
        for (const [index, rotation] of ["0", "1", "0"].entries()) {
            if (previousMode === null) setting("put", "user_rotation", rotation);
            else wm("lock", rotation);
            await delay(1000);
            const display = adb("shell", "dumpsys", "window", "displays");
            const dimensions = /\bcur=(\d+)x(\d+)/.exec(display);
            if (!dimensions) throw new Error("Cannot read current display dimensions.");
            const size = +dimensions[1] > +dimensions[2] ? "800x500" : "500x800";
            const base = path.join(output, "turn-" + index);
            if (canRecord) {
                adb("shell", "screenrecord", "--size", size, "--time-limit", "2", remote);
                adb("pull", remote, base + ".mp4");
                clips.push({ clip: base + ".mp4", size });
            } else {
                const frames = [];
                for (let n = 0; n < 2; n++) {
                    const png = execFileSync(values.adb, ["-s", values.serial, "exec-out", "screencap", "-p"],
                        { timeout: 30000, maxBuffer: 32 * 1024 * 1024 });
                    if (png.length < 8 || png.readUInt32BE(0) !== 0x89504e47) throw new Error("Device did not provide a screenshot.");
                    const filename = base + "-" + n + ".png";
                    fs.writeFileSync(filename, png);
                    frames.push(filename);
                    if (n === 0) await delay(700);
                }
                clips.push({ clip: base, frames, size });
            }
        }
    } finally {
        if (previousMode !== null) wm(...previousMode.split(" "));
        else {
            restore("user_rotation", original);
            restore("accelerometer_rotation", auto);
        }
        adb("shell", "rm", "-f", remote);
    }
    if (clips[0].size === clips[1].size || clips[0].size !== clips[2].size)
        throw new Error("Display did not rotate in both directions.");
    return clips;
}

async function checkClip(page, clip, images) {
    // Use a local video data URL to avoid codec or screenshot differences in adb screencap.
    const content = images ? images.map(file => fs.readFileSync(file).toString("base64")) : fs.readFileSync(clip).toString("base64");
    return page.evaluate(async content => {
        const video = document.createElement("video");
        video.muted = true;
        const wait = event => new Promise((resolve, reject) => {
            const timer = setTimeout(() => reject(new Error("Timed out waiting for " + event)), 5000);
            video.addEventListener(event, () => { clearTimeout(timer); resolve(); }, { once: true });
            video.onerror = () => { clearTimeout(timer); reject(new Error("Cannot decode screen recording")); };
        });
        const canvas = document.createElement("canvas"); canvas.width = 120; canvas.height = 64;
        const ctx = canvas.getContext("2d", { willReadFrequently: true });
        const frames = [];
        function sample(source, width, height) {
            ctx.drawImage(source, width * .29, height * .35, width * .42, height * .19, 0, 0, 120, 64);
            frames.push(ctx.getImageData(0, 0, 120, 64).data);
        }
        if (Array.isArray(content)) {
            for (const png of content) {
                const image = new Image();
                image.src = "data:image/png;base64," + png;
                await image.decode();
                sample(image, image.naturalWidth, image.naturalHeight);
            }
        } else {
            const loaded = wait("loadeddata");
            video.src = "data:video/mp4;base64," + content;
            await loaded;
            for (const instant of [0.2, 1.3]) {
                const sought = wait("seeked"); video.currentTime = instant; await sought;
                sample(video, video.videoWidth, video.videoHeight);
            }
        }
        let changed = 0;
        for (const frame of frames) {
            let color = 0;
            for (let i = 0; i < frame.length; i += 4) {
                const r = frame[i], g = frame[i+1], b = frame[i+2];
                if (Math.max(r,g,b) - Math.min(r,g,b) > 60) color++;
            }
            if (color < 120 * 64 * .15) throw new Error("Color test pattern is missing.");
        }
        for (let i = 0; i < frames[0].length; i += 4)
            for (let c = 0; c < 3; c++) changed += Math.abs(frames[1][i+c] - frames[0][i+c]);
        return changed / (120 * 64);
    }, content);
}

(async () => {
    fs.mkdirSync(output, { recursive: true });
    const clips = await captureTurns();
    const browser = await chromium.launch({ headless: true, executablePath: values.chrome });
    try {
        const page = await browser.newPage();
        for (const { clip, frames, size } of clips) {
            const motion = await checkClip(page, clip, frames);
            if (motion <= 1) throw new Error("Frozen video in " + clip);
            console.log("PASS", path.basename(clip), size, "frame difference", motion.toFixed(2));
        }
    } finally { await browser.close(); }
})().catch(error => { console.error(error.message); process.exitCode = 1; });
