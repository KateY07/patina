-- Patina · 存储架构契约 v1.10 · V005 所有者、负责人与可见范围
-- 执行账号：管理员。新库在 V004 之后执行；已有的 v1.9 库直接执行（先备份）。只执行一次。
-- 须与 v1.10 的程序一起上线：执行后，建档必须带所有者，旧程序不能再建档。

SET time_zone = '+00:00';
USE tldb;

-- ───────── 表结构 ─────────

-- 属性类型：user 一个用户，users 多个用户（只用于基本属性）
ALTER TABLE attribute_def
  DROP CONSTRAINT ck_attribute_def_type,
  ADD CONSTRAINT ck_attribute_def_type CHECK
    (type IN ('text','textarea','integer','number','boolean','date','datetime','select','tags','files','user','users'));

-- 工单：assignee_id 即所有者（列名沿用）；members 为负责人的增减 {"add":[...],"remove":[...]}
ALTER TABLE work_order
  ADD COLUMN members JSON NULL AFTER assignee_id,
  ADD CONSTRAINT ck_work_order_members CHECK
    (members IS NULL OR (JSON_VALID(members) AND JSON_TYPE(members) = 'OBJECT')),
  DROP CONSTRAINT ck_work_order_close,
  ADD CONSTRAINT ck_work_order_close CHECK
    (action <> 'close' OR (title IS NULL AND severity IS NULL AND deadline IS NULL AND assignee_id IS NULL AND members IS NULL));

-- 附件：去重改为按上传人（不同的人上传相同内容各存一份，互不暴露）
ALTER TABLE attachment
  DROP INDEX uk_attachment_sha256,
  ADD UNIQUE KEY uk_attachment_sha256_user (sha256, user_id);

-- ───────── 基本属性：所有者、负责人（排在标签之后） ─────────

INSERT INTO attribute_def (attr_key, label, type, settings, sort_order, is_system, created_by, updated_by)
SELECT 'owner', '所有者', 'user', '{}', sort_order + 2, 1, 1, 1 FROM attribute_def WHERE attr_key = 'tags';
INSERT INTO attribute_def (attr_key, label, type, settings, sort_order, is_system, created_by, updated_by)
SELECT 'members', '负责人', 'users', '{}', sort_order + 4, 1, 1, 1 FROM attribute_def WHERE attr_key = 'tags';

-- ───────── 触发器：建档必须有所有者；所有者必须是启用的管理员或用户 ─────────

DROP TRIGGER trg_item_change_bi;

DELIMITER //

CREATE TRIGGER trg_item_change_bi BEFORE INSERT ON item_change FOR EACH ROW
BEGIN
  SET NEW.recorded_at = UTC_TIMESTAMP(3);
  IF NOT EXISTS (SELECT 1 FROM app_user WHERE id = NEW.user_id AND is_active = 1 AND role IN ('admin', 'user')) THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'item_change: user may not write';
  END IF;
  IF NEW.is_create = 0 AND NOT EXISTS (SELECT 1 FROM item_change WHERE create_key = NEW.item_code) THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'item_change: item is not registered';
  END IF;
  IF (NEW.is_create = 1 OR JSON_EXISTS(NEW.changes, '$.owner')) AND NOT EXISTS
     (SELECT 1 FROM app_user WHERE id = JSON_VALUE(NEW.changes, '$.owner') AND is_active = 1 AND role IN ('admin', 'user')) THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'item_change: invalid owner';
  END IF;
END//

DELIMITER ;

-- ───────── 已有商品：追加一条记录，所有者 = 建档人 ─────────
-- 建档人已停用、是审阅者或 system 时，改为最早的启用的系统管理员

INSERT INTO item_change (request_id, item_code, is_create, changes, defs, note, user_id)
SELECT UUID(), c.item_code, 0,
       JSON_OBJECT('owner', IF(u.id <> 1 AND u.is_active = 1 AND u.role IN ('admin', 'user'), u.id,
                               (SELECT MIN(id) FROM app_user WHERE id <> 1 AND is_active = 1 AND role = 'admin'))),
       JSON_OBJECT('owner', JSON_OBJECT('key', 'owner', 'label', '所有者', 'type', 'user')),
       '升级 v1.10：补充所有者', 1
FROM item_change c JOIN app_user u ON u.id = c.user_id
WHERE c.is_create = 1
ORDER BY c.id;
