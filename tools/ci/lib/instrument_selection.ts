import * as path from "node:path";
import { promisify } from "node:util";
import { execFile } from "node:child_process";
import { fileURLToPath } from "node:url";
import published from "../../instruments/cohort.json" with { type: "json" };

export type InstrumentSelection = {
    name: string;
    version: string;
    sha256: string;
    archive?: string;
    nugetConfig?: string;
    manifest?: string;
    cohortSha256?: string;
    candidate: boolean;
};

/** Select the public release unless a candidate manifest was supplied explicitly. */
export async function instrumentSelection(
    manifest = process.env.HARDWARETEST_CI_COHORT_MANIFEST,
): Promise<InstrumentSelection> {
    if (!manifest) {
        return {
            ...published.tapPackage,
            version: published.version,
            candidate: false,
        };
    }
    if (!path.isAbsolute(manifest)) {
        throw new Error("Candidate manifest requires an absolute path.");
    }
    const verifier = fileURLToPath(
        new URL("../verify_instrument_cohort.py", import.meta.url),
    );
    const { stdout } = await promisify(execFile)("python", [
        verifier,
        "--manifest",
        manifest,
        "--expected-version",
        published.version,
    ], { maxBuffer: 1024 * 1024 });
    return JSON.parse(stdout) as InstrumentSelection;
}

export function instrumentProperties(selection: InstrumentSelection): string[] {
    if (!selection.candidate) {
        return selection.archive
            ? [`-p:InstrumentComponentsReleaseArchive=${selection.archive}`]
            : [];
    }
    return [
        "-p:RestoreLockedMode=true",
        "-p:InstrumentComponentsSourceRoot=",
        `-p:RestoreConfigFile=${selection.nugetConfig}`,
        `-p:InstrumentComponentsReleaseArchive=${selection.archive}`,
        `-p:ApprovedInstrumentComponentsArchiveSha256=${selection.sha256}`,
        `-p:ApprovedInstrumentComponentsBundleVersion=${selection.version}`,
    ];
}

function splitProperties(value: string): string[] {
    const properties: string[] = [];
    let quoted = false;
    let first = 0;
    for (let index = 0; index < value.length; index++) {
        if (value[index] === '"') quoted = !quoted;
        if (!quoted && (value[index] === ";" || value[index] === ",")) {
            properties.push(value.slice(first, index));
            first = index + 1;
        }
    }
    if (quoted) {
        throw new Error("Unbalanced quotes in explicit MSBuild properties.");
    }
    properties.push(value.slice(first));
    return properties;
}

/** Ordinary builds receive the selected tuple; explicit deployment/negative inputs retain their authority. */
export async function selectInstrumentArguments(
    command: string[],
    manifest = process.env.HARDWARETEST_CI_COHORT_MANIFEST,
): Promise<string[]> {
    const separator = command.indexOf("--");
    const buildArguments = separator < 0
        ? command
        : command.slice(0, separator);
    if (
        !manifest ||
        !/^dotnet(?:\.exe)?$/i.test(path.basename(command[0] ?? "")) ||
        !["build", "restore", "publish", "msbuild", "test"].includes(
            command[1]?.toLowerCase(),
        ) ||
        buildArguments.includes("--no-build")
    ) return command;
    const suppliedProperties = buildArguments.flatMap((argument, index) => {
        const inline = /^(?:[-/](?:p|property):|--property:)(.*)$/i.exec(
            argument,
        );
        if (inline) return [inline[1]];
        return /^(?:[-/](?:p|property)|--property)$/i.test(
                buildArguments[index - 1] ?? "",
            )
            ? [argument]
            : [];
    });
    const supplied = suppliedProperties.flatMap(splitProperties).map((value) =>
        value.trim()
    );
    const graphPinned = supplied.some((value) =>
        /^InstrumentComponentsSourceRoot=$/i.test(value)
    );
    if (
        supplied.some((value) =>
            /^InstrumentComponentsSourceRoot=.+/i.test(value)
        )
    ) {
        throw new Error(
            "Candidate qualification requires a package-only InstrumentComponents graph.",
        );
    }
    if (
        suppliedProperties.flatMap(splitProperties).some((value) =>
            /^(?:RestoreConfigFile|InstrumentComponentsReleaseArchive|ApprovedInstrumentComponentsArchiveSha256|ApprovedInstrumentComponentsBundleVersion)=/i
                .test(value)
        )
    ) {
        return graphPinned ? command : [
            ...buildArguments,
            "-p:InstrumentComponentsSourceRoot=",
            ...(separator < 0 ? [] : command.slice(separator)),
        ];
    }
    return [
        ...buildArguments,
        ...instrumentProperties(await instrumentSelection(manifest)),
        ...(separator < 0 ? [] : command.slice(separator)),
    ];
}
