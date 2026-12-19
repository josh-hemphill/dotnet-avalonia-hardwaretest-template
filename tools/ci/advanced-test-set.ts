import { createHash } from "node:crypto";
import * as fs from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { parseArgs } from "node:util";
import { exportLocalSource, localGitValue } from "./lib/local-source.ts";
import { repoRoot } from "./lib/paths.ts";

type Recipe = {
    programId: string;
    programAssets: string[];
    pluginFiles: { source: string; destination: string; rid?: string }[];
    productPlugin?: { directory: string; assembly: string };
    smoke: {
        confirmPrompts: boolean;
        responses: { stepId: string; acknowledgeSeverity: string; values: Record<string, string> }[];
        timeoutSeconds: number;
        dutSerial: string;
        requireTables: string[];
        reports: string[];
    };
};

export function advancedProductAssemblies(product: string, productNamespace?: string) {
    const plugin = productNamespace ?? `HardwareTest.Examples.Product${product}`;
    return { plugin, runner: plugin + ".Runner", tests: plugin + ".Tests" };
}

export const productNamePattern = /^[A-Z][A-Za-z0-9]{0,39}$/;
export const reservedProductName = /^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$/i;
export const productPinFile = "hardwaretest-source.json";
const keywords = new Set("abstract as base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long namespace new null object operator out override params private protected public readonly ref return sbyte sealed short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using virtual void volatile while".split(" "));
const reservedAssemblies = /^(?:(?:InstrumentComponents|OpenTap)(?:\..*)?|HardwareTest(?:\.(?!Examples\.).*)?)$/i;

export function validProductNamespace(value: string) {
    return value.length <= 160 && !reservedAssemblies.test(value) && value.split(".").every(segment =>
        /^[A-Za-z_][A-Za-z0-9_]*$/.test(segment) && !keywords.has(segment) && !reservedProductName.test(segment)
    );
}

/** Materialize the advanced split from the selected template tree. */
export async function createAdvancedTestSet(
    root: string,
    product: string,
    external?: { directory: string; commit: string },
    productNamespace?: string,
): Promise<string> {
    if (
        !productNamePattern.test(product) || reservedProductName.test(product)
    ) {
        throw new Error("Use a non-reserved PascalCase product name of up to 40 ASCII letters and digits.");
    }
    if (productNamespace !== undefined && !validProductNamespace(productNamespace)) {
        throw new Error("Use a product namespace made of dotted C# identifiers, such as Acme.Devices.SignalBoard.");
    }
    const id = product.toLowerCase();
    const examples = join(root, "examples");
    const fixture = join(examples, "AdvancedProcedure");
    const destination = external?.directory ?? join(examples, product);
    if (!external && (await fs.readdir(examples)).some((name) => name.toLowerCase() === id)) {
        throw new Error(`Choose a new product directory: ${destination}`);
    }

    // These three template identities cover code, packaging paths and the project
    // key in the committed Runner lock. Never rewrite case or measurement keys.
    const assemblies = advancedProductAssemblies(product, productNamespace);
    const identities: Record<string, string> = {
        "HardwareTest.Examples.AdvancedProcedure": assemblies.plugin,
        "hardwaretest.examples.advancedprocedure": assemblies.plugin.toLowerCase(),
        "AdvancedProcedure.Runner": assemblies.runner,
        "advanced-procedure": id,
        AdvancedProcedure: product,
        "Advanced Fixture": `${product} Fixture`,
    };
    const identity = (value: string) => value.replace(
        /HardwareTest\.Examples\.AdvancedProcedure|hardwaretest\.examples\.advancedprocedure|AdvancedProcedure\.Runner|advanced-procedure|AdvancedProcedure|Advanced Fixture/g,
        token => identities[token],
    );
    const copy = async (from: string, to = identity(from), rewrite = false) => {
        await fs.mkdir(dirname(join(destination, to)), { recursive: true });
        const input = join(fixture, from);
        if (rewrite) {
            let text = identity(await fs.readFile(input, "utf8"));
            if (external && productNamespace && from === "Runner/ProcedureWorkspace.cs") {
                text = text.replace(`"HardwareTest ${product} Fixture"`, `"${productNamespace}.Plugin"`)
                    .replace(`"${product} Fixture Programs"`, `"${productNamespace}.Programs"`);
            }
            if (external && from.endsWith(".csproj")) {
                text = text.replace(
                    /(<ProjectReference Include=")\.\.\/\.\.\/\.\.\/src\/([^"]+")/g,
                    '$1$(HardwareTestSourceRoot)/src/$2 AdditionalProperties="SourceRevisionId=$(HardwareTestSourceRevision);SourceRevisionDate=$(HardwareTestSourceRevisionDate)"',
                );
                if (from.startsWith("Runner/")) {
                    text = text.replace('<Import Project="../../../src/', '<Import Project="$(HardwareTestSourceRoot)/src/');
                    text = text.replace("<OutputType>Exe</OutputType>", "<OutputType>Exe</OutputType>\n    <DefineConstants>$(DefineConstants);EXTERNAL_PRODUCT</DefineConstants>");
                }
                if (from.startsWith("Plugin/")) {
                    text = text.replace("</Project>", `  <ItemGroup><InternalsVisibleTo Include="${assemblies.tests}" /></ItemGroup>\n</Project>`);
                }
            }
            if (external && productNamespace && (from === "Runner/AdvancedProcedure.csproj" || from.endsWith("Tests.csproj.template"))) {
                const rootNamespace = from.startsWith("Runner/") ? assemblies.runner : assemblies.tests;
                text = text.replace("<PropertyGroup>", `<PropertyGroup>\n    <RootNamespace>${rootNamespace}</RootNamespace>`);
            }
            const contents = from === "Runner/AdvancedProcedure.csproj"
                ? text.replace(";ADVANCED_FIXTURE", "")
                    .replace("<OutputType>Exe</OutputType>", `<OutputType>Exe</OutputType>
    <AssemblyName>${assemblies.runner}</AssemblyName>`)
                : text;
            await fs.writeFile(join(destination, to), contents, { flag: "wx" });
        } else {
            await fs.copyFile(input, join(destination, to), fs.constants.COPYFILE_EXCL);
        }
    };

    if (external) await fs.mkdir(dirname(destination), { recursive: true });
    await fs.mkdir(destination);
    try {
        for (const project of ["Plugin", "Runner"]) {
            for (const file of await fs.readdir(join(fixture, project))) {
                if (/\.(cs|csproj)$/.test(file) || file === "packages.lock.json") {
                    await copy(`${project}/${file}`, undefined, true);
                }
            }
        }
        await copy("INSTRUMENT-COMPONENTS-NOTICE.txt");
        await copy(external ? "Product/External.md" : "Product/README.md", "README.md", true);
        if (external) {
            await fs.copyFile(join(root, "global.json"), join(destination, "global.json"), fs.constants.COPYFILE_EXCL);
            await fs.copyFile(join(root, "LICENSE"), join(destination, "LICENSE"), fs.constants.COPYFILE_EXCL);
            for (const name of ["Directory.Build.props", "Directory.Packages.props"]) {
                await copy("Product/External/" + name, name);
            }
            await copy("Product/External/dirs.proj.template", "dirs.proj", true);
            await copy("Product/External/Tests.csproj.template", `Tests/${product}.Tests.csproj`, true);
            await copy("Product/External/DutProtocolTests.cs.template", "Tests/DutProtocolTests.cs", true);
            await copy("Product/External/gitignore", ".gitignore");
            const pin = productNamespace === undefined
                ? { schemaVersion: 1, product, commit: external.commit }
                : { schemaVersion: 2, product, commit: external.commit, namespace: productNamespace };
            await fs.writeFile(join(destination, productPinFile), JSON.stringify(pin, null, 2) + "\n", { flag: "wx" });
        }
        await copy("Program/prompts/fixture-handoffs.png");
        for (const table of ["station", "tests"]) {
            await copy(`Program/tables/advanced-procedure/${table}.json`);
        }
        await copy("Product/reports/ladder.typ", "Program/reports/ladder.typ");
        await copy("Product/reports/lib/fixture/ladder.typ", "Program/reports/lib/fixture/ladder.typ");

        const recipe = JSON.parse(
            identity(await fs.readFile(join(fixture, "station-deployment.json"), "utf8")),
        ) as Recipe;
        if (external) recipe.productPlugin = { directory: product, assembly: assemblies.plugin };
        recipe.programAssets = [
            `tables/${id}/station.json`,
            `tables/${id}/tests.json`,
            "prompts/fixture-handoffs.png",
            "reports/ladder.typ",
            "reports/lib/fixture/ladder.typ",
        ];
        recipe.smoke = {
            confirmPrompts: true,
            responses: ["loopback-prompt", "dut-prompt"].map((key) => {
                // ProcedurePlan.Key uses the .NET Guid byte order for the first three fields.
                const bytes = createHash("sha256").update(`${id}/product/${key}`).digest();
                const hex = (start: number, end: number) => bytes.subarray(start, end).reverse().toString("hex");
                const stepId = [hex(0, 4), hex(4, 6), hex(6, 8), bytes.toString("hex", 8, 10), bytes.toString("hex", 10, 16)].join("-");
                return { stepId, acknowledgeSeverity: "Safety", values: {} };
            }),
            timeoutSeconds: 90,
            dutSerial: "EXAMPLE-01",
            requireTables: ["Capture.csv", "Evaluated.csv"],
            reports: ["status", "ladder"],
        };
        await fs.writeFile(join(destination, "station-deployment.json"), JSON.stringify(recipe, null, 2) + "\n", { flag: "wx" });
        const sidecar = {
            displayName: `${product} Fixture Procedure (Simulation)`,
            dutFamily: "demo",
            requireSerial: true,
            requireOperator: true,
            reportKinds: recipe.smoke.reports,
            reportTemplates: { ladder: "reports/ladder.typ" },
            defaultReportKind: "status",
            selectionIncludesCleanup: true,
        };
        await fs.writeFile(join(destination, "Program", `${id}.program.json`), JSON.stringify(sidecar, null, 2) + "\n", { flag: "wx" });
        return destination;
    } catch (error) {
        await fs.rm(destination, { recursive: true, force: true });
        throw error;
    }
}

export async function scaffoldPinnedProduct(checkout: string, product: string, directory: string, productNamespace?: string) {
    const commit = await localGitValue(checkout, ["rev-parse", "HEAD"]);
    const stage = await fs.mkdtemp(join(tmpdir(), "ht-product-seed-"));
    try {
        const pinned = await exportLocalSource(checkout, commit, stage);
        return await createAdvancedTestSet(pinned, product, { directory, commit }, productNamespace);
    } finally {
        await fs.rm(stage, { recursive: true, force: true });
    }
}

if (import.meta.main) {
    try {
        const { positionals, values } = parseArgs({
            allowPositionals: true,
            options: { out: { type: "string" }, namespace: { type: "string" } },
        });
        if (positionals.length !== 1) throw new Error("Usage: node tools/ci/advanced-test-set.ts <ProductName> [--out <new-product-directory>] [--namespace <Company.Product>]");
        const [product] = positionals;
        const checkout = repoRoot();
        if (values.out) {
            console.info(await scaffoldPinnedProduct(checkout, product, resolve(values.out), values.namespace));
        } else {
            console.info(await createAdvancedTestSet(checkout, product, undefined, values.namespace));
        }
    } catch (error) {
        console.error(error instanceof Error ? error.message : error);
        process.exitCode = 1;
    }
}
