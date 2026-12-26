// Compiles the native library for this system into prebuilds/. Requires the .NET SDK and a C++ linker
// (on Windows, "Desktop development with C++" of Visual Studio).
"use strict";
const { execFileSync } = require("node:child_process");
const fs = require("node:fs");
const path = require("node:path");

const os = { win32: "win", darwin: "osx", linux: "linux" }[process.platform] ?? process.platform;
const project = path.join(__dirname, "../../src/GraphQLite.NodeJs");
const out = path.join(project, "bin/addon");
const env = { ...process.env };
if (process.platform === "win32") {
    // the linker is found with vswhere, which is not in the PATH by default
    const key = Object.keys(env).find(k => k.toUpperCase() === "PATH");
    env[key] += ";" + path.join(process.env["ProgramFiles(x86)"], "Microsoft Visual Studio/Installer");
}
execFileSync("dotnet", ["publish", project, "-c", "Release", "-r", `${os}-${process.arch}`, "-o", out], { stdio: "inherit", env });

const dir = path.join(__dirname, "prebuilds", `${process.platform}-${process.arch}`);
const lib = "GraphQLite.NodeJs" + ({ win32: ".dll", darwin: ".dylib" }[process.platform] ?? ".so");
fs.mkdirSync(dir, { recursive: true });
fs.copyFileSync(path.join(out, lib), path.join(dir, "graphqlite.node"));
console.log(path.join(dir, "graphqlite.node"));
