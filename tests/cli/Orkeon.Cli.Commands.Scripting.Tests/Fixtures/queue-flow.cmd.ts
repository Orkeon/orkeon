// #502: queueing commands whose dispatch and completed() misbehave on demand, after the word typed. The runs are
// parked by the test through the "script-host" double (GatedScriptHost); "session" (StubSessionStore) is a promise
// only the test, or a cancellation, settles.
//   dispatch: "wait*" awaits the session first, "throw*" throws, anything else launches a run of that name.
//   completed: "hang*" awaits the session, "jsboom*" throws, "limit*" overflows the recursion limit, "chain*" launches
//   a chained run "linked" that holds the slot until it ended.
defineAsyncCommand({
  name: "qflow",
  description: "One at a time, queueing the next lines; misbehaves on demand.",
  maxConcurrent: 1,
  whenBusy: "queue",
  maxQueued: 4,
  dispatch: async (args, ctx) => {
    const word = args.raw[0];
    if (word.indexOf("wait") === 0) {
      await ctx.services.get("session").readMode();
    }
    if (word.indexOf("throw") === 0) {
      throw new Error("dispatch broke:" + word);
    }
    return { ticket: ctx.services.get("script-host").runCrewAsync(word) };
  },
  completed: async (result, ctx) => {
    const p = result.payload;
    if (p.indexOf("hang") === 0) {
      await ctx.services.get("session").readMode();
    }
    if (p.indexOf("jsboom") === 0) {
      throw new Error("render broke");
    }
    if (p.indexOf("limit") === 0) {
      const f = () => f() + 1;
      f();
    }
    if (p.indexOf("chain") === 0) {
      ctx.writeLine("chained:" + ctx.services.get("script-host").runCrewAsync("linked"));
    }
    ctx.writeLine("done:" + p);
  },
});

defineAsyncCommand({
  name: "qpair",
  description: "Two at a time, queueing the next lines.",
  maxConcurrent: 2,
  whenBusy: "queue",
  dispatch: (args, ctx) => ({ ticket: ctx.services.get("script-host").runCrewAsync(args.raw[0]) }),
  completed: (result, ctx) => {
    ctx.writeLine("done:" + result.payload);
  },
});
