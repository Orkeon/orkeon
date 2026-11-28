// #502: an async command that keeps the line its quota refuses, and launches it when the running one ends.
defineAsyncCommand({
  name: "askq",
  description: "Ask an agent in the background, one at a time, queueing the next lines.",
  maxConcurrent: 1,
  whenBusy: "queue",
  maxQueued: 2,
  dispatch(args, ctx) {
    const ticket = ctx.services.get("commands").post("echo", "run", args.raw[0]);
    return { ticket: ticket };
  },
  completed(result, ctx) {
    ctx.writeLine("done:" + result.payload + "@" + ctx.command.rawInput);
  },
});
