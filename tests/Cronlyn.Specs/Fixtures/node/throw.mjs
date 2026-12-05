// Throws an uncaught error: Node prints it with its stack to standard error and exits with 1.
const order = {};
if (order.price === undefined) {
  throw new TypeError("price is undefined");
}
