// Imports the package "greeter" from the node_modules next to it (the build puts it there from packages/, so no npm is needed).
import { greet } from "greeter";

console.log(greet());
