-- Patina · 存储架构契约 v1.9 · V002 只追加保护触发器
-- 执行账号：管理员

USE tldb;

DELIMITER //

-- 写入数据的用户必须是启用的管理员或用户；审阅者只读（契约 D25）

-- item_change：保存时间由数据库决定；非建档行的商品必须已建档；禁止修改和删除
CREATE TRIGGER trg_item_change_bi BEFORE INSERT ON item_change FOR EACH ROW
BEGIN
  SET NEW.recorded_at = UTC_TIMESTAMP(3);
  IF NOT EXISTS (SELECT 1 FROM app_user WHERE id = NEW.user_id AND is_active = 1 AND role IN ('admin', 'user')) THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'item_change: user may not write';
  END IF;
  IF NEW.is_create = 0 AND NOT EXISTS (SELECT 1 FROM item_change WHERE create_key = NEW.item_code) THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'item_change: item is not registered';
  END IF;
END//

CREATE TRIGGER trg_item_change_bu BEFORE UPDATE ON item_change FOR EACH ROW
BEGIN
  SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'item_change is append-only';
END//

CREATE TRIGGER trg_item_change_bd BEFORE DELETE ON item_change FOR EACH ROW
BEGIN
  SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'item_change is append-only';
END//

-- attribute_def：禁止删除；key、类型、is_system、创建信息不可改；系统属性不可停用
CREATE TRIGGER trg_attribute_def_bu BEFORE UPDATE ON attribute_def FOR EACH ROW
BEGIN
  IF NEW.attr_key <> OLD.attr_key
     OR NEW.type <> OLD.type
     OR NEW.is_system <> OLD.is_system
     OR NEW.created_at <> OLD.created_at
     OR NEW.created_by <> OLD.created_by
     OR (OLD.is_system = 1 AND NEW.is_active <> OLD.is_active) THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'attribute_def: column is immutable';
  END IF;
END//

CREATE TRIGGER trg_attribute_def_bd BEFORE DELETE ON attribute_def FOR EACH ROW
BEGIN
  SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'attribute_def cannot be deleted';
END//

-- app_user：禁止删除；id、username、创建时间不可改；修改时间由数据库决定
CREATE TRIGGER trg_app_user_bi BEFORE INSERT ON app_user FOR EACH ROW
BEGIN
  SET NEW.created_at = UTC_TIMESTAMP(3), NEW.updated_at = UTC_TIMESTAMP(3);
END//

CREATE TRIGGER trg_app_user_bu BEFORE UPDATE ON app_user FOR EACH ROW
BEGIN
  IF NEW.id <> OLD.id OR NEW.username <> OLD.username OR NEW.created_at <> OLD.created_at THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'app_user: column is immutable';
  END IF;
  SET NEW.updated_at = UTC_TIMESTAMP(3);
END//

CREATE TRIGGER trg_app_user_bd BEFORE DELETE ON app_user FOR EACH ROW
BEGIN
  SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'app_user cannot be deleted';
END//

-- work_order：保存时间由数据库决定；更新、关闭必须针对已创建且未关闭的工单；
-- 责任人必须是启用的管理员或用户；禁止修改和删除
CREATE TRIGGER trg_work_order_bi BEFORE INSERT ON work_order FOR EACH ROW
BEGIN
  SET NEW.recorded_at = UTC_TIMESTAMP(3);
  IF NOT EXISTS (SELECT 1 FROM app_user WHERE id = NEW.user_id AND is_active = 1 AND role IN ('admin', 'user')) THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'work_order: user may not write';
  END IF;
  IF NEW.assignee_id IS NOT NULL AND NOT EXISTS
     (SELECT 1 FROM app_user WHERE id = NEW.assignee_id AND is_active = 1 AND role IN ('admin', 'user')) THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'work_order: invalid assignee';
  END IF;
  IF NEW.action <> 'create' THEN
    IF NOT EXISTS (SELECT 1 FROM work_order WHERE create_key = NEW.wo_id) THEN
      SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'work_order: unknown work order';
    END IF;
    IF EXISTS (SELECT 1 FROM work_order WHERE close_key = NEW.wo_id) THEN
      SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'work_order: work order is closed';
    END IF;
  END IF;
END//

CREATE TRIGGER trg_work_order_bu BEFORE UPDATE ON work_order FOR EACH ROW
BEGIN
  SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'work_order is append-only';
END//

CREATE TRIGGER trg_work_order_bd BEFORE DELETE ON work_order FOR EACH ROW
BEGIN
  SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'work_order is append-only';
END//

-- tag：禁止删除；id 和创建信息不可改；修改时间由数据库决定
CREATE TRIGGER trg_tag_bi BEFORE INSERT ON tag FOR EACH ROW
BEGIN
  SET NEW.created_at = UTC_TIMESTAMP(3), NEW.updated_at = UTC_TIMESTAMP(3);
  IF NOT EXISTS (SELECT 1 FROM app_user WHERE id = NEW.created_by AND is_active = 1 AND role IN ('admin', 'user')) THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'tag: user may not write';
  END IF;
END//

CREATE TRIGGER trg_tag_bu BEFORE UPDATE ON tag FOR EACH ROW
BEGIN
  IF NEW.id <> OLD.id OR NEW.created_at <> OLD.created_at OR NEW.created_by <> OLD.created_by THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'tag: column is immutable';
  END IF;
  IF NOT EXISTS (SELECT 1 FROM app_user WHERE id = NEW.updated_by AND is_active = 1 AND role IN ('admin', 'user')) THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'tag: user may not write';
  END IF;
  SET NEW.updated_at = UTC_TIMESTAMP(3);
END//

CREATE TRIGGER trg_tag_bd BEFORE DELETE ON tag FOR EACH ROW
BEGIN
  SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'tag cannot be deleted';
END//

-- attachment：上传时间由数据库决定；禁止修改和删除
CREATE TRIGGER trg_attachment_bi BEFORE INSERT ON attachment FOR EACH ROW
BEGIN
  SET NEW.recorded_at = UTC_TIMESTAMP(3);
  IF NOT EXISTS (SELECT 1 FROM app_user WHERE id = NEW.user_id AND is_active = 1 AND role IN ('admin', 'user')) THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'attachment: user may not write';
  END IF;
END//

CREATE TRIGGER trg_attachment_bu BEFORE UPDATE ON attachment FOR EACH ROW
BEGIN
  SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'attachment is append-only';
END//

CREATE TRIGGER trg_attachment_bd BEFORE DELETE ON attachment FOR EACH ROW
BEGIN
  SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'attachment is append-only';
END//

DELIMITER ;
