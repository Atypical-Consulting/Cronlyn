// Leaves a promise rejection unhandled: Node prints it to standard error and exits with 1.
Promise.reject(new Error("fetch failed"));
