import React from 'react';
import HealthOverview from './health-overview.jsx';
import CleanupList from './cleanup.jsx';

export default function Health({ data, volumes, busy, send, size, openFile, openAgent }) {
  return <div className="health-dashboard">
    <HealthOverview health={data.health} volumes={volumes} connections={data.connections} duplicates={data.duplicates}
      healthPending={data.healthPending} healthError={data.healthError}
      indexes={data.indexStatus?.entries} busy={busy} send={send} size={size} marks={data.cleanupMarks} openFile={openFile} />
    {!!data.cleanupMarks?.length && <div className="health-marks">
      <CleanupList marks={data.cleanupMarks} busy={busy} send={send} openEntry={openFile} openAgent={openAgent} />
    </div>}
  </div>;
}
