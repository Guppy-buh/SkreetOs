'use strict';
// What the phone asks of another computer through the hub (docs/SYNC.md 7.6), without the page around it (app.js draws it;
// tests/web/commands.test.mjs runs this in Node). Each command gets its id here, so asking again after a lost answer never does it twice.

const isUid = s => /^[0-9a-f]{32}$/.test(s || '');
const newId = () => [...crypto.getRandomValues(new Uint8Array(16))].map(b => b.toString(16).padStart(2, '0')).join('');   // also without HTTPS

// Sends an order, a few times when the hub can't be reached. When every answer got lost, the same order keeps its id for a while:
// tapping Send again then finds out what became of the first one.
function orders(api, pause = 1500, tries = 3) {
  const lost = new Map();   // what was asked → its id
  return {
    // The hub lists these. The ones whose answer was lost: they did get there, so the page has to say so and take their text out of
    // its box. From then on the same words are a new message.
    seen(ids) {
      const found = [...lost].filter(([, id]) => ids.includes(id));
      for (const [what] of found) lost.delete(what);
      return found.map(([, id]) => id);
    },
    async send(order) {
      const what = JSON.stringify([order.target, order.command, order.args, order.expect, order.files]), id = lost.get(what) || newId();
      lost.delete(what);
      for (let n = 1; ; n++) {
        try { return await api('v2/commands', { id, ...order }); }
        catch (e) {
          if (!e.lost) throw e;
          if (n >= tries) {
            lost.set(what, id);
            throw Object.assign(new Error("Couldn't reach the hub, so this may not have gone through. Sending the same again is safe: it's never done twice."), { id });
          }
        }
        await new Promise(done => setTimeout(done, pause * n));
      }
    }
  };
}

const commandNames = {
  'chat.send': 'Message', 'chat.stop': 'Stop', 'approval.answer': 'Answer to a request', 'orchestrator.send': 'Message to the orchestrator', 'orchestrator.clear': 'Clear the orchestrator chat', 'task.launch': 'Start an agent',
  'task.create': 'New task', 'task.move': 'Move a task', 'task.priority': 'Change priority', 'task.pin': 'Pin or unpin', 'task.rename': 'Rename a task', 'need.resolve': 'Mark as done'
};

const isOpen = c => c.state === 'Waiting' || c.state === 'Delivered';
const isBad = c => ['Refused', 'NotSent', 'Expired', 'Unknown'].includes(c.state);
const isTaken = c => isOpen(c) || c.state === 'Done';

// How far a command is, in words. name: its computer. until: when a waiting one runs out, as text.
function commandState(c, name, online, until) {
  const why = c.message ? ': ' + c.message : '.';
  switch (c.state) {
    case 'Waiting': return online ? `On its way to ${name}` : `${name} is offline. This waits for it until ${until}.`;
    case 'Delivered': return c.command === 'chat.send' ? `${name} has it. It goes out when the agent is free.` : `${name} is on it`;
    case 'Done': return c.message || 'Done';
    case 'Refused': return 'Refused' + why;
    case 'NotSent': return 'Not sent' + why;
    case 'Expired': return 'Too late' + why;
    case 'Cancelled': return c.message || 'Cancelled';
    default: return 'Not known if this was done' + why;
  }
}

// Why another computer can't be used from here, or null.
function controlProblem(c, name) {
  if (!c) return "That computer isn't on this hub any more.";
  if (c.control === 'on') return null;
  return c.control === 'update' ? `SkreetOs on ${name} is too old to be used from here. Update it there; until then you can only look.`
    : `You can only look at ${name} from here. To use it, allow it on that PC once: Settings → Connections → SkreetOs hub → Allow control from my phone.`;
}
