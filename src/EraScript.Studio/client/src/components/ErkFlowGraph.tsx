import { Card, Chip } from '@heroui/react';
import type { VisualFlowGraph } from '../types';

interface ErkFlowGraphProps {
  graph: VisualFlowGraph;
  activeBlockId: string | null;
  onSelectBlock: (blockId: string) => void;
}

const NODE_COLORS: Record<string, { fill: string; stroke: string }> = {
  section: { fill: '#2a1d4a', stroke: '#a78bfa' },
  dialogue: { fill: '#152946', stroke: '#60a5fa' },
  narration: { fill: '#1e2436', stroke: '#94a3b8' },
  action: { fill: '#352712', stroke: '#fbbf24' },
  condition: { fill: '#123128', stroke: '#34d399' },
  choice: { fill: '#3a1a28', stroke: '#fb7185' },
  return: { fill: '#231c47', stroke: '#818cf8' },
};

export function ErkFlowGraph({ graph, activeBlockId, onSelectBlock }: ErkFlowGraphProps) {
  if (!graph.nodes.length) {
    return (
      <Card className="border border-border bg-surface p-8 text-center text-muted">
        当前口上暂无流程图节点。
      </Card>
    );
  }

  const nodeW = 216;
  const nodeH = 58;
  const gapX = 252;
  const gapY = 88;
  const pad = 28;

  const maxCol = Math.max(...graph.nodes.map((n) => n.column), 0);
  const maxRow = Math.max(...graph.nodes.map((n) => n.row), 0);
  const svgW = Math.max(760, (maxCol + 1) * gapX + pad * 2);
  const svgH = (maxRow + 1) * gapY + pad * 2;

  const posMap = new Map(
    graph.nodes.map((n) => [n.id, { x: pad + n.column * gapX, y: pad + n.row * gapY, node: n }]),
  );

  return (
    <Card className="border border-border bg-surface overflow-hidden">
      <Card.Header className="flex flex-row items-center justify-between py-2.5 px-4 border-b border-border">
        <Card.Title className="text-xs font-semibold uppercase tracking-wider text-muted">
          对话树与分支流程图 (点击节点即时同步舞台帧)
        </Card.Title>
        <div className="flex items-center gap-1.5">
          <Chip size="sm" variant="soft" color="accent">
            {graph.nodes.length} 节点
          </Chip>
          <Chip size="sm" variant="soft" color="default">
            {graph.edges.length} 连线
          </Chip>
        </div>
      </Card.Header>
      <Card.Content className="p-0 overflow-auto flow-canvas-bg max-h-[calc(100vh-160px)]">
        <svg width={svgW} height={svgH} className="block">
          <defs>
            <marker
              id="era-arrow"
              viewBox="0 0 10 10"
              refX="8"
              refY="5"
              markerWidth="6"
              markerHeight="6"
              orient="auto-start-reverse"
            >
              <path d="M 0 0 L 10 5 L 0 10 z" fill="#64748b" />
            </marker>
          </defs>

          {graph.edges.map((e, idx) => {
            const a = posMap.get(e.from);
            const b = posMap.get(e.to);
            if (!a || !b) return null;
            const x1 = a.x + nodeW / 2;
            const y1 = a.y + nodeH;
            const x2 = b.x + nodeW / 2;
            const y2 = b.y;
            const midY = (y1 + y2) / 2;
            const stroke =
              e.kind === 'choice'
                ? '#fb7185'
                : e.kind === 'true'
                  ? '#34d399'
                  : e.kind === 'false'
                    ? '#94a3b8'
                    : '#64748b';

            return (
              <g key={`${e.from}_${e.to}_${idx}`}>
                <path
                  d={`M ${x1} ${y1} C ${x1} ${midY}, ${x2} ${midY}, ${x2} ${y2}`}
                  fill="none"
                  stroke={stroke}
                  strokeWidth={1.8}
                  markerEnd="url(#era-arrow)"
                />
                {e.label && (
                  <text
                    x={(x1 + x2) / 2}
                    y={midY - 5}
                    fill={stroke}
                    fontSize={10}
                    textAnchor="middle"
                  >
                    {e.label}
                  </text>
                )}
              </g>
            );
          })}

          {graph.nodes.map((n) => {
            const pos = posMap.get(n.id)!;
            const c = NODE_COLORS[n.kind] ?? NODE_COLORS.dialogue;
            const isSelected = Boolean(n.blockId && n.blockId === activeBlockId);

            return (
              <g
                key={n.id}
                transform={`translate(${pos.x}, ${pos.y})`}
                className="cursor-pointer group"
                onClick={() => {
                  if (n.blockId) onSelectBlock(n.blockId);
                }}
              >
                <rect
                  width={nodeW}
                  height={nodeH}
                  rx={10}
                  fill={c.fill}
                  stroke={isSelected ? '#ffffff' : c.stroke}
                  strokeWidth={isSelected ? 2.6 : 1.5}
                  className="transition-all group-hover:brightness-115"
                />
                <text x={12} y={22} fill="#f8fafc" fontSize={12} fontWeight={700}>
                  {n.title}
                </text>
                <text x={12} y={42} fill="#cbd5e1" fontSize={11}>
                  {n.subtitle}
                </text>
                <text x={nodeW - 10} y={18} fill="#94a3b8" fontSize={9} textAnchor="end">
                  L{n.line}
                </text>
              </g>
            );
          })}
        </svg>
      </Card.Content>
    </Card>
  );
}
