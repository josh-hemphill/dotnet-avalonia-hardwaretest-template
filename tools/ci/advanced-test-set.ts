import * as fs from "node:fs/promises";
import { dirname, join } from "node:path";
import { repoRoot } from "./lib/paths.ts";

type Recipe = {
    programId: string;
    programAssets: string[];
    pluginFiles: { source: string; destination: string; rid?: string }[];
    smoke: {
        confirmPrompts: boolean;
        timeoutSeconds: number;
        dutSerial: string;
        requireTables: string[];
        reports: string[];
    };
};

export function advancedProductAssemblies(product: string) {
    const plugin = `HardwareTest.Examples.Product${product}`;
    return { plugin, runner: plugin + ".Runner" };
}

/** Materialize source beside the fixture, inheriting the reviewed checkout's build inputs. */
export async function createAdvancedTestSet(
    root: string,
    product: string,
): Promise<string> {
    if (
        !/^[A-Z][A-Za-z0-9]{0,39}$/.test(product) ||
        /^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$/i.test(product)
    ) {
        throw new Error("Use a non-reserved PascalCase product name of up to 40 ASCII letters and digits.");
    }
    const id = product.toLowerCase();
    const examples = join(root, "examples");
    const fixture = join(examples, "AdvancedProcedure");
    const destination = join(examples, product);
    if ((await fs.readdir(examples)).some((name) => name.toLowerCase() === id)) {
        throw new Error(`Choose a new product directory: ${destination}`);
    }

    // These three template identities cover code, packaging paths and the project
    // key in the committed Runner lock. Never rewrite case or measurement keys.
    const assemblies = advancedProductAssemblies(product);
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
            const text = identity(await fs.readFile(input, "utf8"));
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
        await copy("Product/README.md", "README.md", true);
        await copy("Program/prompts/fixture-handoffs.png");
        for (const table of ["station", "tests"]) {
            await copy(`Program/tables/advanced-procedure/${table}.json`);
        }
        await copy("Product/reports/ladder.typ", "Program/reports/ladder.typ");
        await copy("Product/reports/lib/fixture/ladder.typ", "Program/reports/lib/fixture/ladder.typ");

        const recipe = JSON.parse(
            identity(await fs.readFile(join(fixture, "station-deployment.json"), "utf8")),
        ) as Recipe;
        recipe.programAssets = [
            `tables/${id}/station.json`,
            `tables/${id}/tests.json`,
            "prompts/fixture-handoffs.png",
            "reports/ladder.typ",
            "reports/lib/fixture/ladder.typ",
        ];
        recipe.smoke = {
            confirmPrompts: true,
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

if (import.meta.main) {
    try {
        const args = process.argv.slice(2);
        if (args.length !== 1) throw new Error("Usage: node tools/ci/advanced-test-set.ts <ProductName>");
        console.info(await createAdvancedTestSet(repoRoot(), args[0]));
    } catch (error) {
        console.error(error instanceof Error ? error.message : error);
        process.exitCode = 1;
    }
}
