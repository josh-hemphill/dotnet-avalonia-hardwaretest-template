import * as path from "node:path";

/** Enumerate the actual C# projects. dotnet format does not inspect traversal projects. */
export function formatProjects(
  root: string,
  projects: readonly string[],
): string[] {
  const unique = [...new Set(projects.map(project => path.resolve(root, project)))].sort();
  if (unique.length === 0) {
    throw new Error("Cannot format an empty project graph");
  }
  return unique;
}
