import { memo, useMemo } from 'react'
import PropTypes from 'prop-types'
import { Background, Controls, Handle, MarkerType, Position, ReactFlow, ReactFlowProvider } from '@xyflow/react'
import '@xyflow/react/dist/style.css'
import { useNavigate } from 'react-router-dom'
import { useTranslation } from 'react-i18next'
import Icon from '../../components/Icon'
import { formatRelativeTime } from '../../utils/dateUtils'
import { ASSET_NODE_WIDTH, STEP_NODE_WIDTH, assetPath, lineageFlow, runStatusTone } from './assetHelpers'

const AssetNode = memo(function AssetNode({ data }) {
  const { t } = useTranslation('assets')
  const last = data.lastMaterialization
  const tone = runStatusTone(last?.runStatus)

  return (
    <div className={'ast-node ast-node--asset' + (data.focused ? ' is-focused' : '') + (data.stale ? ' is-stale' : '')} style={{ width: ASSET_NODE_WIDTH }}>
      <Handle type="target" position={Position.Left} isConnectable={false} />
      <div className="ast-node-head">
        <Icon name="dataset" size={15} />
        <span className="ast-node-key" title={data.assetKey}>{data.assetKey}</span>
      </div>
      <div className="ast-node-meta">
        {last ? (
          <span className={`mv-status tone-${tone ?? 'idle'}`}>{formatRelativeTime(last.at)}</span>
        ) : (
          <span className="mv-table-dim">{t('never')}</span>
        )}
        {data.stale && <span className="ast-stale">{t('stale')}</span>}
      </div>
      <Handle type="source" position={Position.Right} isConnectable={false} />
    </div>
  )
})

AssetNode.propTypes = { data: PropTypes.object.isRequired }

const StepNode = memo(function StepNode({ data }) {
  return (
    <div className={'ast-node ast-node--step' + (data.workflowActive === false ? ' is-off' : '')} style={{ width: STEP_NODE_WIDTH }}>
      <Handle type="target" position={Position.Left} isConnectable={false} />
      <div className="ast-node-head">
        <Icon name="account_tree" size={14} />
        <span className="ast-node-key" title={data.workflowName}>{data.workflowName}</span>
      </div>
      <div className="ast-node-meta"><span className="mv-table-muted">{data.stepName}</span></div>
      <Handle type="source" position={Position.Right} isConnectable={false} />
    </div>
  )
})

StepNode.propTypes = { data: PropTypes.object.isRequired }

const nodeTypes = { asset: AssetNode, step: StepNode }
const edgeDefaults = { markerEnd: { type: MarkerType.ArrowClosed, width: 16, height: 16 } }

/**
 * The lineage of data assets: assets and the workflow steps between them, upstream on the left. A click on an asset opens
 * its page, a click on a step opens its workflow.
 */
function AssetLineageGraph({ graph, focus = null, height = 480 }) {
  const { t } = useTranslation('assets')
  const navigate = useNavigate()
  const { nodes, edges } = useMemo(() => lineageFlow(graph, focus), [graph, focus])

  if (nodes.length === 0) {
    return <div className="ast-graph-empty"><Icon name="hub" size={32} /><p>{t('lineage.empty')}</p></div>
  }

  const open = (_, node) => {
    if (node.type === 'asset') {
      if (node.data.assetKey !== focus) navigate(assetPath(node.data.assetKey))
    } else if (node.data.workflowId) {
      navigate(`/workflows/${node.data.workflowId}`)
    }
  }

  return (
    <div className="ast-graph" style={{ height }} role="figure" aria-label={t('lineage.title')}>
      <ReactFlowProvider>
        <ReactFlow
          nodes={nodes}
          edges={edges}
          nodeTypes={nodeTypes}
          defaultEdgeOptions={edgeDefaults}
          onNodeClick={open}
          nodesDraggable={false}
          nodesConnectable={false}
          elementsSelectable={false}
          fitView
          fitViewOptions={{ padding: 0.2, maxZoom: 1.1 }}
          minZoom={0.2}
          proOptions={{ hideAttribution: true }}
        >
          <Background gap={16} size={1} />
          <Controls showInteractive={false} />
        </ReactFlow>
      </ReactFlowProvider>
    </div>
  )
}

AssetLineageGraph.propTypes = {
  graph: PropTypes.shape({ nodes: PropTypes.array, edges: PropTypes.array }),
  focus: PropTypes.string,
  height: PropTypes.number,
}

export default AssetLineageGraph
