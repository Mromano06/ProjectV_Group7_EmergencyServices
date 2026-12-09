import { useRef, useState } from 'react';
import { useDispatchStore } from '../state/DispatchContext';

const MAX = 5;

export default function RequestUnitsDialog() {
  const { units, requestUnits, releasedUnitIds } = useDispatchStore();
  const ref = useRef<HTMLDialogElement>(null);
  const [picked, setPicked] = useState<string[]>([]);
  const [sending, setSending] = useState(false);

  const requestable = units.filter((u) => u.active && !releasedUnitIds.includes(u.id));

  const toggle = (id: string) =>
    setPicked((p) => (p.includes(id) ? p.filter((x) => x !== id) : p.length < MAX ? [...p, id] : p));

    const submit = async () => {
        setSending(true);
        const failed = await requestUnits(requestable.filter((u) => picked.includes(u.id)));
        setSending(false);
        setPicked([]);                          // always reset
        if (failed === 0) ref.current?.close();
    };

  return (
    <>
      <button className="panel-btn" onClick={() => ref.current?.showModal()}>Request from HR</button>
      <dialog ref={ref} className="stats-dialog request-dialog">
        <header className="panel-header">
          <h2>Request units ({picked.length}/{MAX})</h2>
          <button className="panel-btn" onClick={() => ref.current?.close()}>Close</button>
        </header>
        <ul className="panel-list">
          {requestable.map((u) => (
            <li key={u.id}>
              <label className="unit-item">
                <input type="checkbox" checked={picked.includes(u.id)}
                  disabled={!picked.includes(u.id) && picked.length >= MAX}
                  onChange={() => toggle(u.id)} />
                <span className="unit-text">
                  <span className="unit-name">{u.callSign}</span>
                  <span className="unit-sub">{u.type} · {u.homeStation}</span>
                </span>
              </label>
            </li>
          ))}
          {requestable.length === 0 && <li className="panel-empty">No units to request.</li>}
        </ul>
        <footer className="panel-footer">
          <button className="send-btn" disabled={picked.length === 0 || sending} onClick={() => void submit()}>
            {sending ? 'Sending…' : `Request ${picked.length} unit(s)`}
          </button>
        </footer>
      </dialog>
    </>
  );
}