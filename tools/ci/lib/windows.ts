// Independent VSTest processes preserve the serial OpenTAP and Avalonia fixtures.
// These classes dominated recent full Windows TRX timings. Keep new classes in
// the complement automatically. Compare with the unfiltered run when rebalancing.
const groups = {
    build: [
        "AuthoringBuildShellCopyTests",
        "AuthoringBuildShellGraphTests",
        "AuthoringBuildSnapshotTests",
        "AuthoringBuildBoundaryTests",
        "AuthoringBuildShellProfileTests",
    ],
    library: [
        "BundledLibraryBootstrapTests",
        "StandaloneVisaBootstrapTests",
        "LibraryInstrumentCatalogTests",
    ],
    workflows: [
        "AuthoringActionableFindingsTests",
        "PackProtectionTests",
        "AuthoringStandaloneClaimTests",
        "StandaloneVisaPreparationClaimTests",
        "AuthoringPlanInitializationTests",
        "AuthoringImportBoundaryTests",
        "AuthoringHomeReadinessTests",
    ],
} as const;

export const authoringGroups = [...Object.keys(groups), "other"];

export function windowsSuites(profile: "fast" | "full"): string[] {
    const shared = ["windows", "windows-e2e"];
    return profile === "fast"
        ? [...shared, "windows-smoke"]
        : [...shared, "windows-ui", ...authoringGroups.map(key => "windows-authoring-" + key)];
}

export function authoringFilter(group: string): string {
    if (group === "other") {
        return Object.values(groups).flat().map(name => "FullyQualifiedName!~." + name + ".").join("&");
    }
    if (!Object.hasOwn(groups, group)) throw new Error("Unknown authoring group: " + group);
    return groups[group as keyof typeof groups].map(name => "FullyQualifiedName~." + name + ".").join("|");
}
